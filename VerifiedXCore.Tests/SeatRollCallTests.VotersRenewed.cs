using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Once finality has stood still for a whole exit time the seats in force vote (Globals.FinalityVotersRenewedHeight), not those of the last
    /// final checkpoint: these can only get fewer while it stands still, as whoever comes back or joins has no vote before the next.
    /// </summary>
    public partial class SeatRollCallTests
    {
        private static List<string> Addresses(IEnumerable<Seat> seats) => seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();

        /// <summary>
        /// Some seats go away, are suspended and come back. Before a checkpoint with them is final others stop voting: for good, or online, with
        /// their heartbeats going on. Never more than half are away at once, and no more than two of the voters of the last final
        /// checkpoint may be left. After a whole exit time (1,200 blocks) those here vote, a change point interval (600) later their votes decide and
        /// finality goes on, and none of them is suspended. Without the rule it stands still for good.
        /// </summary>
        [Theory]
        [InlineData(10, 4, 3, true, 0, true, true)]
        [InlineData(10, 4, 3, true, 0, false, true)]     // without the roll call
        [InlineData(13, 6, 5, false, 0, true, true)]     // all honest
        [InlineData(10, 4, 3, false, 3, true, true)]     // and three seats join
        [InlineData(10, 4, 3, true, 0, true, false)]
        public async Task FinalityGoesOn_WhenOthersStopVotingAsSomeComeBack(int seats, int cameBack, int stop, bool online, int join, bool rollCall, bool rule)
        {
            await Network(seats, Start);
            Globals.FinalityLeastVotesHeight = Start;
            Globals.FinalityVotersRenewedHeight = rule ? Start : long.MaxValue;
            Globals.SeatSuspendedExitBlocks = 1_200;
            var (back, stopped, voting) = (_seats.Take(cameBack).ToList(), _seats.Skip(cameBack).Take(stop).ToList(), _seats.Skip(cameBack + stop).ToList());
            await Carry(60, 61, _seats);
            await Carry(61, 62, _seats);
            await RunTerm(stopped.Concat(voting).ToList(), new List<Seat>(), Voting.Stopped, 63, 1_201);
            Assert.Equal(0, Seated(back));
            await RunTerm(stopped.Concat(voting).ToList(), back, Voting.Stopped, 63, 1_801);
            Assert.Equal(seats, Seated(_seats));                                                   // all are back, finality is healthy
            var final = Finality.LastFinal()!.Epoch;

            if (!rollCall) Globals.SeatRollCallHeight = long.MaxValue;
            for (var i = 0; i < join; i++)
            {
                var joins = NewSeat();
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = joins.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
                SeatRows.Upsert(new ValidatorSeatRow { Address = joins.Address, State = SeatState.Queued, QueuedAtHeight = 1_800, AgedAtHeight = 1, BondFundedSinceHeight = 1, LastSignOfLifeHeight = 1_800 });
                back.Add(joins);
            }
            var others = back.Concat(online ? stopped : new List<Seat>()).ToList();
            await RunTerm(voting, others, Voting.Stopped, 63, FinalityVote.HeightOf(final) + 1_800, onceVoters: back);
            Assert.Equal(final, Finality.LastFinal()!.Epoch);
            await RunTerm(voting, others, Voting.Stopped, 63, 3_661, onceVoters: back);
            if (!rule)
            {
                Assert.Equal(final, Finality.LastFinal()!.Epoch);
                return;
            }
            Assert.True(Finality.LastFinal()!.Epoch >= 363, $"last final epoch {Finality.LastFinal()!.Epoch}");
            Assert.Equal(voting.Count + back.Count, Seated(voting.Concat(back)));
        }

        /// <summary>
        /// Four seats were suspended at the last final checkpoint and are back, one of its voters left since. Every checkpoint has one list of voters,
        /// whatever block carries their votes: the last one short of a whole exit time (and, below the height, one after it) those of
        /// the last final checkpoint, the next the seats in force. The four seats' nodes, the pool, the blocks and what counts as evidence
        /// go by the same list, and the votes cast under the old one decide the old checkpoint and nothing else. Those cast under the new one
        /// decide nothing before a change point interval is over (FinalityVoterListsTests).
        /// </summary>
        [Theory]
        [InlineData(1_800)]
        [InlineData(600)]
        [InlineData(1_801)]     // the first checkpoint a whole exit time later is still below the height
        public async Task EveryCheckpointHasOneListOfVoters(long height)
        {
            await Network(10, Start);
            Globals.FinalityLeastVotesHeight = Start;
            Globals.FinalityVotersRenewedHeight = height;
            Globals.SeatSuspendedExitBlocks = 1_200;
            var (left, stay, back) = (_seats[0], _seats.Skip(1).Take(5).ToList(), _seats.Skip(6).ToList());
            BackWithoutAVote(back.ToArray());
            ValidatorSeats.RequestLeave(left.Address, 1_100, toS3C: false);                       // as the bonds do, which are off here
            var next = height > 1_800 ? 181 : 180;                                                // the first voted for by the seats in force
            var last = next - 1;
            await Through(1_795);
            Assert.Equal((10 - 1, 60L), (Seated(_seats), Finality.LastFinal()!.Epoch));
            Assert.Equal(Addresses(stay), Finality.VotersFor(60, last));
            Assert.Equal(!(height > 1_800), Finality.VotersFor(60, 180).Contains(back[0].Address));
            Assert.True(Finality.IsVoterOf(back[0].Address, 60, 181));                             // votes for a checkpoint ahead, whose seats are not taken yet
            Assert.False(Finality.IsVoterOf(back[0].Address, 60, last));

            await Through(Opens(last));
            Assert.Equal(Addresses(stay), Finality.VotersFor(60, last));
            Assert.Equal(Addresses(stay.Concat(back)), Finality.VotersFor(60, next));
            var node = back[0];
            FinalityVoteRecord.UseMemoryForTests(true);
            SigningRecord.UseMemoryForTests(true);
            try
            {
                FinalityVoteService.LocalKey = () => (node.Address, node.Key, node.Pub);
                Assert.Equal("not a voter of this link", await FinalityVoteService.VoteOnceAsync());
                await Apply(Opens(last) + 1, VotesTx(stay.Take(3).Select(s => Vote(s, 60, last)), Opens(last) + 1));
                await Through(Opens(next));
                Assert.StartsWith(FinalityVote.Prefix, await FinalityVoteService.VoteOnceAsync());
            }
            finally
            {
                FinalityVoteService.LocalKey = () => ("", null, "");
                FinalityVoteRecord.UseMemoryForTests(false);
            }

            var block = Opens(next) + 1;
            string? Refused(Seat s, long target) => Finality.Refusal(new List<Finality.Carried> { new(Vote(s, 60, target).Vote, Vote(s, 60, target).Signature) }, block);
            Assert.Contains("not a voter of the link", Refused(back[1], last));
            Assert.Null(Refused(back[1], next));
            var (early, inTime) = (Vote(back[1], 60, last), Vote(back[1], 60, next));
            Assert.Equal("the voter is not one of its link's voters", FinalityVotePool.Receive(early.Vote.Text, early.Signature));
            Assert.Null(FinalityVotePool.Receive(inTime.Vote.Text, inTime.Signature));
            foreach (var (seat, then, now) in new[] { (stay[0], true, true), (back[1], false, true), (left, true, false) })
                Assert.Equal((then, now), (SlashingEvidence.MayHaveCounted(seat.Address, 60, last, block), SlashingEvidence.MayHaveCounted(seat.Address, 60, next, block)));

            // Three of the five old voters voted: four are needed there, six of the nine seats in force here.
            Assert.Equal((4, 6), (Finality.QuorumFor(60, last, block).Need, Finality.QuorumFor(60, next, block).Need));
            await Apply(block, VotesTx(stay.Concat(back).Select(s => Vote(s, 60, next)), block));
            Assert.Equal(60, Finality.LastJustified()!.Epoch);
            await Apply(block + 1, VotesTx(new[] { Vote(stay[3], 60, last) }, block + 1));             // still by its own list
            Assert.Equal(last, Finality.LastJustified()!.Epoch);
        }

        public enum Speak { AtTheStart, AtTheEnd, OfTheReturnedToo }

        /// <summary>
        /// Four of ten seats stop voting, their heartbeats go on, and four that are back had no vote. These get theirs within the twelve checkpoints
        /// judged and vote for every one from there. That they did not vote for those before says nothing: the six name the four that
        /// stopped, who are suspended, and finality goes on. The four that are back are not named, at the start of the
        /// window or at its end, and not suspended either when most of the seats do name them.
        /// </summary>
        [Theory]
        [InlineData(830, Speak.AtTheStart)]         // a vote from epoch 143; at 1,500 the seats speak of 137 to 148
        [InlineData(1_120, Speak.AtTheEnd)]          // from epoch 172; at 1,790 they speak of 166 to 177, as the change point judges
        [InlineData(1_120, Speak.OfTheReturnedToo)]
        public async Task SeatsThatJustGotTheirVote_AreNotSuspendedForTheCheckpointsBefore(long exitTime, Speak said)
        {
            await Network(10, Start);
            Globals.FinalityLeastVotesHeight = Globals.FinalityVotersRenewedHeight = Start;
            Globals.SeatSuspendedExitBlocks = exitTime;
            var (voting, stopped, back) = (_seats.Take(2).ToList(), _seats.Skip(2).Take(4).ToList(), _seats.Skip(6).ToList());
            var first = FinalityVote.EpochOf(Start + exitTime);
            BackWithoutAVote(back.ToArray());
            Task Run(long before) => RunTerm(voting, back.Concat(stopped).ToList(), Voting.Stopped, 61, before, onceVoters: back);
            void Name(IEnumerable<Seat> named)
            {
                var members = ValidatorSeats.SetInForceAt(1_800)!.Members;
                foreach (var s in voting.Concat(back))
                    Assert.Equal(Addresses(named), SeatRollCall.Decode(members, ValidatorSeats.Row(s.Address)!.RollCallNotVoting).OrderBy(a => a, StringComparer.Ordinal));
            }
            await Run(1_501);
            Name(stopped);
            await Run(1_790);
            if (said != Speak.AtTheStart)
                await Apply(1_790, voting.Concat(back).Select(s =>
                {
                    Globals.ValidatorAddress = s.Address;
                    return said == Speak.OfTheReturnedToo ? Life(s, rollCall: Naming(stopped.Concat(back), 1_800))
                        : Signed(s, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, VBTCValidatorHeartbeatService.HeartbeatData(new { ValidatorAddress = s.Address, IPAddress = "8.8.8.8", FrostPublicKey = s.Pub, IsS3C = false }, 1_790));
                }).ToArray());
            await Run(1_800);
            Assert.Equal((10, 60L), (Seated(_seats), Finality.LastFinal()!.Epoch));
            Assert.All(back, s => Assert.Equal((false, true), (Finality.VoteCarried(first - 1, s.Address), Finality.VoteCarried(first, s.Address))));
            Name(said == Speak.OfTheReturnedToo ? stopped.Concat(back) : stopped);
            await Run(1_861);
            Assert.Equal((4, 0), (Seated(back), Seated(stopped)));
            await Run(Start + exitTime + 660);                                                    // their votes decide after a change point interval
            Assert.Equal((4, 0), (Seated(back), Seated(stopped)));
            Assert.True(Finality.LastFinal()!.Epoch >= first + 60);
        }

        public enum LeavesOut { Nobody, ThoseBack, OneMoreThanNeeded }

        /// <summary>
        /// Finality stood still for a whole exit time and the seats in force vote. A committee that carries the votes of the last final checkpoint's
        /// voters and leaves out those of the seats that got theirs since is proven to keep finality standing still. One that carries
        /// every vote is not blamed, at any block, nor one that lacks a vote more than are needed: until the new voters decide (Finality.MayDecide)
        /// it is not that vote that keeps a checkpoint from being justified.
        /// </summary>
        [Theory]
        [InlineData(LeavesOut.ThoseBack)]
        [InlineData(LeavesOut.OneMoreThanNeeded)]
        [InlineData(LeavesOut.Nobody)]
        public async Task ACommitteeThatLeavesOutTheVotesOfTheSeatsInForce_IsProven(LeavesOut left)
        {
            var leavesOut = left == LeavesOut.ThoseBack;
            await NetworkWithCommittee(11);
            Globals.FinalityLeastVotesHeight = Globals.FinalityVotersRenewedHeight = Start;
            await RunCommittee(Opens(118), _ => _seats, Honest);
            var final = Finality.LastFinal()!.Epoch;
            var first = final + 15;                                                                // the first checkpoint voted for by the seats in force
            Globals.SeatSuspendedExitBlocks = 150;
            Assert.True(FinalityVote.HeightOf(first) > 1_210);
            var (old, back) = (_seats.Take(3).ToList(), _seats.Skip(6).ToList());
            var inForce = left == LeavesOut.OneMoreThanNeeded ? _seats : old.Concat(back).ToList();  // all eleven, or as many as are needed
            bool Carries(string voter) => !leavesOut || old.Any(s => s.Address == voter);
            bool Reaches(string voter) => left != LeavesOut.OneMoreThanNeeded || voter != back[0].Address;
            BackWithoutAVote(back.ToArray());
            SeatRollCallService.Seconds = () => _seconds;                                         // the reset put the real clock back
            string? blamed = null;
            await RunCommittee(Opens(first + (leavesOut ? 9 : 63)), t => t < first ? old : inForce, (_, votes, tip) => votes.Where(v => Carries(v.Vote.Voter) && Reaches(v.Vote.Voter)).Select(v => (v, tip + 2)),
                tip => blamed ??= Finality.JudgeCensorship(tip));
            Assert.Equal(11, Seated(_seats));
            Assert.Equal((leavesOut, !leavesOut), (blamed != null, Finality.LastFinal()!.Epoch >= first + 60));    // where the votes decide
            if (leavesOut) Assert.StartsWith("no checkpoint justified", blamed);
            Assert.Equal(leavesOut, SeatRollCallService.CommitteeHoldsBackVotes(Globals.LastBlock.Height) != null); // the other proof, by the votes held back
        }
    }
}
