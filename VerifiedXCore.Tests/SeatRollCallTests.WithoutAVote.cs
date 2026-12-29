using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Seats that have no vote yet, in P only since the last final checkpoint: a node hears them by their heartbeats, so those that are here
    /// are enough to have the ones that are gone suspended. However few can vote then, a group under a third decides nothing alone.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>Seats that were suspended when finality stopped and are back in P since: they have no vote before another checkpoint is final.</summary>
        private static void BackWithoutAVote(params Seat[] seats)
        {
            var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
            var set = ValidatorSeats.SetAt(Start)!;
            foreach (var seat in seats)
            {
                var row = ValidatorSeats.Row(seat.Address)!;
                (row.State, row.SuspendedAtHeight) = (SeatState.Suspended, Start);
                SeatRows.Update(row);
                set.Members.Remove(seat.Address);
            }
            sets.Update(set);
            ResetCaches();
        }

        /// <summary>
        /// Finality has stopped: four of ten seats are gone, or online and vote no more. Of the six others some have no vote yet. Those that
        /// vote hear each other by their votes, no more than half, and the others by their heartbeats: the six name the four, the
        /// change point suspends them, and finality goes on, as it does when all six vote. Three voters are fewer than a third of
        /// the ten seats: they could be a dishonest group, and finality waits.
        /// </summary>
        [Theory]
        [InlineData(0, false, true)]
        [InlineData(1, false, true)]
        [InlineData(2, false, true)]
        [InlineData(3, false, false)]
        [InlineData(0, true, true)]
        [InlineData(1, true, true)]
        [InlineData(2, true, true)]
        public async Task SeatsThatHoldFinalityUp_AreSuspended_ThoughSomeOfThoseHereCannotVoteYet(int cannotVote, bool online, bool goesOn)
        {
            await Network(10, Start);
            Globals.FinalityLeastVotesHeight = Start;
            var (here, four) = (_seats.Take(6).ToList(), _seats.Skip(6).ToList());
            var (voting, back) = (here.Take(6 - cannotVote).ToList(), here.Skip(6 - cannotVote).ToList());
            BackWithoutAVote(back.ToArray());
            var changePoint = cannotVote > 0 ? 1_800 : 1_200;                                       // they are back in P at 1,200, and named by nobody before
            Task Run(long before) => RunTerm(voting, back.Concat(online ? four : new List<Seat>()).ToList(), Voting.Stopped, 61, before);
            await Run(changePoint - 599);
            Globals.SeatSuspendBlocks = cannotVote > 0 ? 1_000 : 500;
            await Run(changePoint);
            Assert.Equal((10, 60L), (Seated(_seats), Finality.LastFinal()!.Epoch));
            Assert.Equal(voting.Concat(four).Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), Finality.VotersFor(Finality.LastJustified()!.Epoch, FinalityVoteService.TargetEpochAt(Globals.LastBlock.Height)));
            await Run(changePoint + 60);
            Assert.Equal((6, 0), (Seated(here), Seated(four)));
            Assert.All(four, s => Assert.Equal(online, ValidatorSeats.Row(s.Address)!.SuspendedForFinality));
            Assert.Equal(goesOn, Finality.LastFinal()!.Epoch > FinalityVote.EpochOf(changePoint));
            if (goesOn) Assert.Empty(here.Select(s => s.Address).Except(Finality.VotersFor(Finality.LastJustified()!.Epoch, FinalityVoteService.TargetEpochAt(Globals.LastBlock.Height))));
        }

        /// <summary>
        /// Some seats are gone, and those left are more than half, but not all of them can vote. The dishonest ones, less than a third, name the
        /// gone, and the change point suspends them. However few voters are left, the dishonest ones decide nothing alone.
        /// </summary>
        [Theory]
        [InlineData(10, 3, 2, 1)]
        [InlineData(16, 5, 3, 1)]
        [InlineData(10, 3, 1, 2)]
        [InlineData(7, 2, 1, 1)]
        [InlineData(13, 4, 2, 1)]
        [InlineData(13, 4, 2, 3)]
        public async Task HoweverFewVotersAreLeft_AGroupUnderAThirdDecidesNothing(int seats, int dishonest, int honest, int withoutAVote)
        {
            await Network(seats, Start);
            Globals.FinalityLeastVotesHeight = Start;
            var bad = _seats.Take(dishonest).ToList();
            var voting = _seats.Take(dishonest + honest).ToList();
            var back = _seats.Skip(voting.Count).Take(withoutAVote).ToList();
            var gone = _seats.Skip(voting.Count + withoutAVote).ToList();
            BackWithoutAVote(back.ToArray());
            await RunTerm(voting, back, Voting.Stopped, 61, 1_201);
            Globals.SeatSuspendBlocks = 1_000;
            await RunTerm(voting, back, Voting.Stopped, 61, 1_790);
            await Apply(1_790, bad.Select(s => Life(s, rollCall: Naming(gone, 1_800))).ToArray());
            await RunTerm(voting, back, Voting.Stopped, 61, 1_801);
            Assert.Equal((seats, voting.Count + withoutAVote), (ValidatorSeats.SetAt(1_800)!.Reference, Seated(voting.Concat(back))));
            Assert.Equal((voting.Count + withoutAVote) * 2 > seats ? 0 : gone.Count, Seated(gone));
            var source = Finality.LastJustified()!.Epoch;
            await Carry(source, 180, bad);
            Assert.Equal(source, Finality.LastJustified()!.Epoch);
        }

        /// <summary>
        /// Ten seats, three of them dishonest, never more than four away at once. Four go away and are suspended, finality goes on without them, and
        /// they are back in P after it stopped, as the other three went away. The other three are suspended: the dishonest seats are the only
        /// voters left, and decide nothing.
        /// </summary>
        [Fact]
        public async Task ADishonestGroup_AsTheOnlyVotersLeft_DecidesNothing()
        {
            await Network(10, Start);
            Globals.FinalityLeastVotesHeight = Start;
            var (bad, back, gone) = (_seats.Take(3).ToList(), _seats.Skip(3).Take(4).ToList(), _seats.Skip(7).ToList());
            await Carry(60, 61, _seats);
            await Carry(61, 62, _seats);
            await RunTerm(bad.Concat(gone).ToList(), new List<Seat>(), Voting.Stopped, 63, 1_201);
            Assert.Equal(0, Seated(back));
            await RunTerm(bad.Concat(gone).ToList(), back, Voting.Stopped, 63, 1_781);
            await RunTerm(bad, back, Voting.Stopped, 63, 2_390);
            await Apply(2_390, bad.Select(s => Life(s, rollCall: Naming(gone, 2_400))).ToArray());
            await RunTerm(bad, back, Voting.Stopped, 63, 2_401);
            Assert.Equal((7, 0), (Seated(bad.Concat(back)), Seated(gone)));
            var (final, source) = (Finality.LastFinal()!.Epoch, Finality.LastJustified()!.Epoch);
            Assert.Equal(3, Finality.VotersFor(source, source + 1).Count);
            await Carry(source, 240, bad);
            Assert.Equal((final, source), (Finality.LastFinal()!.Epoch, Finality.LastJustified()!.Epoch));
        }

        /// <summary>
        /// A node counts a seat that has no vote yet only while its heartbeats come in here: with five votes heard it then hears more
        /// than half of ten, and names the four that are gone. It names nobody when only blocks bring them, as a node that is cut off may
        /// still get blocks; when the last came in more than 600 blocks ago; when it hears four votes, so no more than half; or for a
        /// change point below the height.
        /// </summary>
        [Theory]
        [InlineData(5, true, 1_649, 1_800, true)]
        [InlineData(5, false, 1_649, 1_800, false)]
        [InlineData(5, true, 1_650, 1_800, false)]
        [InlineData(4, true, 1_649, 1_800, false)]
        [InlineData(5, true, 1_649, 1_801, false)]
        public async Task ASeatWithoutAVote_IsHeard_OnlyByAHeartbeatThatCameInLately(int votes, bool arrives, long at, long ruleFrom, bool names)
        {
            await Network(10, Start);
            Globals.FinalityLeastVotesHeight = ruleFrom;
            BackWithoutAVote(_seats[5]);
            await RunTerm(_seats.Take(votes).ToList(), new List<Seat> { _seats[5] }, Voting.Stopped, 61, 1_110, heartbeatsArrive: arrives);
            await RunTerm(_seats.Take(votes).ToList(), new List<Seat>(), Voting.Stopped, 61, 1_201);
            Assert.Equal(SeatState.Seat, StateOf(_seats[5]));
            Globals.SeatSuspendBlocks = 1_000;
            await RunTerm(_seats.Take(votes).ToList(), new List<Seat>(), Voting.Stopped, 61, at);
            Globals.ValidatorAddress = _seats[0].Address;
            var row = SeatRows.FindById(_seats[0].Address);                                        // as if it had said nothing yet
            (row.RollCallFor, row.RollCallSilent, row.RollCallNotVoting) = (null, null, null);
            SeatRows.Update(row);
            var said = SeatRollCallService.StatementFor(at);
            var gone = names ? _seats.Skip(6).Select(s => s.Address).ToHashSet() : new HashSet<string>();
            Assert.Equal(gone, Said(said?.Silent));
            Assert.Equal(gone, Said(said?.NotVoting));
        }

        /// <summary>
        /// The node restarts after the last heartbeat of a seat without a vote came in, and hears the votes again since. The seat still counts as heard, so the node names the four that are
        /// gone. After a restart on blocks from before the heartbeat it does not.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AHeartbeatThatCameIn_CountsAfterARestart(bool onThoseBlocks)
        {
            await Network(10, Start);
            Globals.FinalityLeastVotesHeight = 1_800;
            BackWithoutAVote(_seats[5]);
            var voting = _seats.Take(5).ToList();
            await RunTerm(voting, new List<Seat> { _seats[5] }, Voting.Stopped, 61, 1_110);
            var rows = DbContext.DB_Config!.GetCollection<SeatRollCallService.ArrivedLife>(SeatRollCallService.LifeCollection);
            Assert.InRange(rows.FindById(_seats[5].Address).At, 1_040, 1_060);
            if (!onThoseBlocks) rows.Upsert(new SeatRollCallService.ArrivedLife { Id = _seats[5].Address, At = 5_000 });
            SeatRollCallService.ResetForTests();
            await RunTerm(voting, new List<Seat>(), Voting.Stopped, 61, 1_201);
            Globals.SeatSuspendBlocks = 1_000;
            await RunTerm(voting, new List<Seat>(), Voting.Stopped, 61, 1_640);
            Globals.ValidatorAddress = _seats[0].Address;
            var row = SeatRows.FindById(_seats[0].Address);                                        // as if it had said nothing yet
            (row.RollCallFor, row.RollCallSilent, row.RollCallNotVoting) = (null, null, null);
            SeatRows.Update(row);
            var gone = onThoseBlocks ? _seats.Skip(6).Select(s => s.Address).ToHashSet() : new HashSet<string>();
            Assert.Equal(gone, Said(SeatRollCallService.StatementFor(1_640)?.Silent));
        }

        /// <summary>A node that runs on keeps no row of a validator whose heartbeats stopped, once the last one counts for nothing any more. Those of the others stay.</summary>
        [Fact]
        public async Task AHeartbeatThatCountsForNothingAnyMore_LeavesNoRow()
        {
            await Network(10, Start);
            var voting = _seats.Take(9).ToList();
            await RunTerm(voting, new List<Seat> { _seats[9] }, Voting.Regular, 61, 1_110);
            var rows = DbContext.DB_Config!.GetCollection<SeatRollCallService.ArrivedLife>(SeatRollCallService.LifeCollection);
            Assert.Equal(_seats.Select(s => s.Address).ToHashSet(), rows.FindAll().Select(r => r.Id).ToHashSet());
            await RunTerm(voting, new List<Seat>(), Voting.Regular, 61, 1_800);
            Assert.Equal(voting.Select(s => s.Address).ToHashSet(), rows.FindAll().Select(r => r.Id).ToHashSet());
        }

        /// <summary>
        /// Seats leave after others were suspended. Eleven seats: three dishonest, two honest voters, one that has no vote yet, five gone. An honest
        /// voter's request to leave is served at the change point that suspends the five. Three votes would be two thirds of the four voters
        /// left; the dishonest three decide nothing alone, and with the fourth finality goes on.
        /// </summary>
        [Fact]
        public async Task ASeatThatLeaves_DoesNotLetTheOthersDecideAlone()
        {
            await Network(11, Start);
            Globals.FinalityLeastVotesHeight = Start;
            var (bad, honest, back) = (_seats.Take(3).ToList(), _seats.Skip(3).Take(2).ToList(), _seats[5]);
            BackWithoutAVote(back);
            var voting = bad.Concat(honest).ToList();
            await RunTerm(voting, new List<Seat> { back }, Voting.Stopped, 61, 1_201);
            Globals.SeatSuspendBlocks = 1_000;
            await RunTerm(voting, new List<Seat> { back }, Voting.Stopped, 61, 1_795);
            ValidatorSeats.RequestLeave(honest[1].Address, 1_794, toS3C: false);
            await RunTerm(voting, new List<Seat> { back }, Voting.Stopped, 61, 1_801);
            var source = Finality.LastJustified()!.Epoch;
            Assert.Equal((0, 4, 10), (Seated(_seats.Skip(6)), Finality.VotersFor(source, source + 1).Count, ValidatorSeats.SetAt(1_800)!.Reference));
            await Carry(source, 180, bad);
            Assert.Equal(source, Finality.LastJustified()!.Epoch);
            await RunTerm(bad.Append(honest[0]).ToList(), new List<Seat> { back }, Voting.Stopped, 181, 1_840);
            Assert.True(Finality.LastFinal()!.Epoch >= 181, $"last final epoch {Finality.LastFinal()!.Epoch}");
        }

        /// <summary>
        /// Seats that are online and do not vote name each other and those that are gone. Ten seats: three dishonest, one honest voter, four
        /// that do not vote, one that has no vote yet, one gone. Those that do not vote are suspended, and the dishonest three, who would
        /// be two thirds of the voters left, decide nothing alone.
        /// </summary>
        [Fact]
        public async Task SeatsThatDoNotVote_AndAreSuspended_DoNotLetTheOthersDecideAlone()
        {
            await Network(10, Start);
            Globals.FinalityLeastVotesHeight = Start;
            var (bad, idle, back) = (_seats.Take(3).ToList(), _seats.Skip(4).Take(4).ToList(), _seats[8]);
            BackWithoutAVote(back);
            var (voting, others) = (_seats.Take(4).ToList(), idle.Append(back).ToList());
            await RunTerm(voting, others, Voting.Stopped, 61, 1_201);
            Globals.SeatSuspendBlocks = 1_000;
            await RunTerm(voting, others, Voting.Stopped, 61, 1_790);
            var naming = Naming(new[] { _seats[9] }, 1_800);
            naming["NotVoting"] = Naming(idle.Append(_seats[9]), 1_800)["Silent"];
            await Apply(1_790, bad.Select(s => Life(s, rollCall: naming)).ToArray());
            await RunTerm(voting, others, Voting.Stopped, 61, 1_801);
            Assert.Equal((0, 5), (Seated(idle), Seated(voting.Append(back))));
            var source = Finality.LastJustified()!.Epoch;
            Assert.Equal((4, 4), (Finality.VotersFor(source, source + 1).Count, Finality.QuorumFor(source, source + 1, 1_801).Need));
            await Carry(source, 180, bad);
            Assert.Equal(source, Finality.LastJustified()!.Epoch);
        }
    }
}
