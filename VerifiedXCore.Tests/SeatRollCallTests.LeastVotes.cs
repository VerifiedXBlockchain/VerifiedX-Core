using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Few voters do not decide for all the seats (Globals.FinalityLeastVotesHeight): votes from before the last final checkpoint count for
    /// nothing, and a checkpoint needs votes of at least a third of the seats.
    /// </summary>
    public partial class SeatRollCallTests
    {
        // ── Votes from an old checkpoint ───────────────────────────────────────────────────────────────────

        /// <summary>
        /// Ten seats, never more than four away, and finality healthy all the time. Four seats go away, are suspended and come back; later
        /// three others go away and are suspended. Of the voters of a checkpoint made final while the four were out three are left. From
        /// the first block at the height their votes from it count for nothing; in the last one below they count as before.
        /// </summary>
        [Theory]
        [InlineData(true, true, true)]
        [InlineData(true, true, false)]     // without the roll call
        [InlineData(true, false, true)]     // the last block below the height
        [InlineData(false, false, true)]    // three of ten from the newest source: too few before, too
        public async Task VotesFromAnOldCheckpoint_DecideNothing_WhenItsOtherVotersAreSuspended(bool oldSource, bool rule, bool rollCall)
        {
            await Network(10, Start);
            SigningRecord.UseMemoryForTests(true);
            if (!rollCall) (Globals.SeatRollCallHeight, Globals.SeatSuspendBlocks) = (long.MaxValue, 500);
            var (bad, first, second) = (_seats.Take(3).ToList(), _seats.Skip(3).Take(4).ToList(), _seats.Skip(7).ToList());
            var (withoutFirst, withoutSecond) = (bad.Concat(second).ToList(), bad.Concat(first).ToList());
            await Carry(60, 61, _seats);
            await Carry(61, 62, _seats);
            await RunTerm(withoutFirst, new List<Seat>(), Voting.Stopped, 63, 1_201);
            Assert.Equal(6, Seated(_seats));
            Globals.SeatSuspendBlocks = 1_000;                                                    // a returning seat needs a sign of life within this less one term
            await RunTerm(withoutFirst, first, Voting.Stopped, 63, 1_801);
            Assert.Equal(10, Seated(_seats));
            await RunTerm(withoutFirst, first, Voting.Stopped, 63, 1_841);                        // the four vote again once a checkpoint with them is final
            await RunTerm(_seats, new List<Seat>(), Voting.Stopped, 63, 1_890);
            Globals.SeatSuspendBlocks = 500;
            await RunTerm(withoutSecond, new List<Seat>(), Voting.Stopped, 63, 2_460);
            Assert.Equal(7, Seated(_seats));

            const long old = 150;                                                                 // final while the first four were out
            var target = Finality.LastFinal()!.Epoch + 3;
            await RunTerm(withoutSecond, new List<Seat>(), Voting.Stopped, 63, Opens(target));
            Assert.Equal(bad.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), Finality.VotersFor(old, old + 1));
            Globals.FinalityLeastVotesHeight = Opens(target) + (rule ? 0 : 1);
            await CarryVotesFrom(oldSource ? old : Finality.LastJustified()!.Epoch, target, bad, count: oldSource && !rule);
        }

        /// <summary>
        /// No outage at all: seats join one by one, and some of the start leave. The voters of an old checkpoint that are still seats are
        /// under a third of all by then, or it has the seats of the start alone, and those are under a third since others joined.
        /// </summary>
        [Theory]
        [InlineData(7, 2, 5, true)]
        [InlineData(4, 1, 3, true)]
        [InlineData(4, 1, 3, false)]
        [InlineData(2, 2, 5, true)]
        [InlineData(2, 2, 5, true, true)]
        [InlineData(2, 2, 5, false)]
        public async Task VotesFromAnOldCheckpoint_DecideNothing_AfterSeatsJoinedAndLeft(int seats, int dishonest, int join, bool rule, bool sameState = false)
        {
            await Network(seats, Start);
            SigningRecord.UseMemoryForTests(true);
            if (rule) Globals.FinalityLeastVotesHeight = Start;
            Globals.SeatSuspendBlocks = 1_000;
            var (bad, honest, now) = (_seats.Take(dishonest).ToList(), _seats.Skip(dishonest).ToList(), _seats.ToList());
            await Carry(60, 61, _seats);
            await Carry(61, 62, _seats);
            for (var i = 0; i < join; i++)
            {
                var changePoint = 1_200L + i * 600;
                await RunTerm(now, new List<Seat>(), Voting.Stopped, 63, changePoint - 20);
                if (i < honest.Count) ValidatorSeats.RequestLeave(honest[i].Address, changePoint - 21, toS3C: false); // as the bonds do, which are off here
                var joins = NewSeat();
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = joins.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
                SeatRows.Upsert(new ValidatorSeatRow { Address = joins.Address, State = SeatState.Queued, QueuedAtHeight = changePoint - 21, AgedAtHeight = 1, BondFundedSinceHeight = 1, LastSignOfLifeHeight = changePoint - 21 });
                _seats.Add(joins);
                ResetCaches();
                await RunTerm(now, new List<Seat>(), Voting.Stopped, 63, changePoint + 1);
                if (i < honest.Count) now.Remove(honest[i]);
                await RunTerm(now, new List<Seat> { joins }, Voting.Stopped, 63, changePoint + 41);   // it votes once a checkpoint with it is final
                now.Add(joins);
                Assert.Equal((now.Count, now.Count), (Seated(now), Seated(_seats)));
            }
            Assert.True(dishonest * 3 < now.Count);

            const long old = 100;
            Assert.Equal(bad.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), Finality.VotersFor(old, old + 1));
            var target = Finality.LastFinal()!.Epoch + 3;
            await RunTerm(now, new List<Seat>(), Voting.Stopped, 63, Opens(target));
            await CarryVotesFrom(old, target, bad, count: !rule, sameState);
            if (!rule) return;
            await RunTerm(now.Except(bad).ToList(), new List<Seat>(), Voting.Stopped, 63, Opens(target + 4)); // the others go on
            Assert.True(Finality.LastFinal()!.Epoch > target);
        }

        /// <summary>
        /// A block carries votes from <paramref name="source"/> while finality is healthy. Where they <paramref name="count"/> they justify
        /// their checkpoint. Where they do not they change nothing, whether they are for the <paramref name="sameState"/> this node has or
        /// for another: it applies the block, the checkpoint is not justified, and it goes on signing.
        /// </summary>
        private static async Task CarryVotesFrom(long source, long target, List<Seat> voters, bool count, bool sameState = false)
        {
            Assert.Equal(target - 2, Finality.LastFinal()!.Epoch);
            var votes = voters.Select(s =>
            {
                var v = Vote(s, source, target).Vote;
                v = new FinalityVote { ChainId = v.ChainId, SourceEpoch = source, SourceHash = v.SourceHash, TargetEpoch = target, TargetHash = v.TargetHash, TargetCommitment = count || sameState ? v.TargetCommitment : new string('a', 64), Voter = s.Address };
                return new FinalityVotePool.Received(v, SignatureService.CreateSignature(v.Text, s.Key, s.Pub));
            }).ToList();
            foreach (var v in votes) Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature));
            var height = Opens(target);
            Assert.Equal(votes.Count, Finality.Includable(height).Count);
            var block = new Block { Height = height, Hash = Hex(height), PrevHash = Hex(height - 1), StateRoot = "root" + height, Timestamp = 1_800_000_000L + height, Transactions = new List<Transaction> { VotesTx(votes, height) } };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block));
            Assert.DoesNotContain("two thirds of the seats committed", SigningRecord.Refusal(height + 1) ?? "");
            Assert.Equal(count, Finality.Checkpoint(target)?.Justified == true);
            Globals.LastBlock = block;
        }

        // ── The votes a checkpoint needs ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Two thirds of the voters, and no fewer votes than a third of the seats, rounded up: of the lower of the seats at the last final
        /// checkpoint and those now. Below the height two thirds of the voters.
        /// </summary>
        [Theory]
        [InlineData(10, 10, 10, true, 7)]
        [InlineData(5, 10, 10, true, 4)]
        [InlineData(4, 10, 10, true, 4)]
        [InlineData(4, 10, 9, true, 3)]
        [InlineData(1, 10, 10, true, 4)]        // one voter is not enough, whatever it does
        [InlineData(0, 10, 10, true, 4)]
        [InlineData(4, 10, 40, true, 4)]        // a set that grew while finality stood still
        [InlineData(4, 10, 4, true, 3)]         // the seats that are gone no longer count
        [InlineData(4, 10, 10, false, 3)]
        [InlineData(1, 10, 10, false, 1)]
        public async Task ACheckpoint_NeedsVotesOfAThirdOfTheSeats(int voters, int seatsThen, int seatsNow, bool rule, int need)
        {
            await Network(10, Start);
            await Through(1_210);
            Globals.FinalityLeastVotesHeight = rule ? 1_211 : 1_212;
            foreach (var s in _seats)
            {
                var row = ValidatorSeats.Row(s.Address)!;
                row.State = _seats.IndexOf(s) < voters ? SeatState.Seat : SeatState.Suspended;
                SeatRows.Update(row);
            }
            foreach (var (at, seats) in new[] { (Start, seatsThen), (1_200L, seatsNow) })
            {
                var set = ValidatorSeats.SetAt(at)!;
                set.Reference = seats;
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Update(set);
            }
            ResetCaches();
            var quorum = Finality.QuorumFor(60, 61, 1_211);
            Assert.Equal((voters, need), (quorum.Voters.Count, quorum.Need));
        }

        /// <summary>No count of seats and voters lets a group under a third of the seats decide, and half of the seats voting are always enough of them.</summary>
        [Fact]
        public void TheLeastVotes_AreMoreThanAGroupUnderAThirdHas_AndInReachOfHalfTheSeats()
        {
            for (var seats = 1; seats <= 1_024; seats++)
                for (var voters = 0; voters <= seats; voters++)
                {
                    var need = Finality.Need(voters, seats);
                    Assert.True(need * 3 >= seats, $"{voters} of {seats}");
                    if (voters * 2 > seats) Assert.Equal(Finality.Need(voters), need);              // nothing changes while more than half vote
                }
        }

        /// <summary>
        /// Six of eleven seats are suspended, five vote. The committee carries every vote it is sent: those of two. The other three, under a third of
        /// the seats, show theirs to everyone else too late to be passed on. They are more than a third of the voters left, which made a
        /// proof against the committee; from the height they are no more than what a group under a third can hide.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task VotesHiddenFromTheCommittee_AreNoProof_WhenFewVotersAreLeft(bool rule)
        {
            await NetworkWithCommittee(11);
            Globals.FinalityLeastVotesHeight = rule ? Globals.LastBlock.Height : long.MaxValue;
            foreach (var s in _seats.Skip(6).Append(_seats[0]))
            {
                var row = ValidatorSeats.Row(s.Address)!;
                (row.State, row.SuspendedAtHeight) = (SeatState.Suspended, Globals.LastBlock.Height);
                SeatRows.Update(row);
            }
            ResetCaches();
            SeatRollCallService.Seconds = () => _seconds;
            var hides = _seats.Skip(1).Take(3).Select(s => s.Address).ToHashSet();
            var blamed = false;
            await RunCommittee(Opens(75), _ => _seats.Skip(1).Take(5), (_, votes, tip) => votes.Where(v => !hides.Contains(v.Vote.Voter)).Select(v => (v, tip + 2)),
                tip => blamed |= Finality.JudgeCensorship(tip) != null, s => hides.Contains(s.Address) ? 7 : 0);
            Assert.Equal((5, 11), (Finality.VotersFor(Finality.LastJustified()!.Epoch, FinalityVoteService.TargetEpochAt(Globals.LastBlock.Height)).Count, ValidatorSeats.SetInForceAt(Globals.LastBlock.Height)!.Reference));
            Assert.Equal(!rule, blamed);
            var (source, tip) = (Finality.LastJustified()!.Epoch, Globals.LastBlock.Height);
            var hidden = _seats.Skip(1).Take(3).Select(s => Vote(s, source, 73).Vote).ToList();
            Assert.Equal(!rule, Finality.HeldBack(73, hidden, _ => false, tip + 1, new Dictionary<long, Finality.Quorum>()));
            Assert.True(Finality.HeldBack(73, hidden, _ => true, tip + 1, new Dictionary<long, Finality.Quorum>())); // passed on to the committee they are a proof
        }
    }
}
