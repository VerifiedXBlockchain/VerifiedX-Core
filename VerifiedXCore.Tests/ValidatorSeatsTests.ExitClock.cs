using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ValidatorSeatsTests
    {
        /// <summary>
        /// A returning seat still queued when the exit time from its first suspension has run is off the reference from there
        /// and joins as a new seat; going quiet again in the queue then does not suspend it back into the reference.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AReturningSeatStillQueuedAtItsExitTime_JoinsAsANewSeat_FromTheHeight(bool rule)
        {
            var prior = Globals.CeremonyLivenessHeight;
            try
            {
                Globals.CeremonyLivenessHeight = rule ? Seats : long.MaxValue;
                await EightSeats();
                await Apply(850, Heartbeats(_old.Take(5)));
                await Apply(900);                                         // _old[5.._7] suspended
                await Apply(950, Heartbeats(_old.Take(8)));
                await Apply(1_000);                                       // all three return to the queue; one enters
                var third = _old.Skip(5).Take(3).Select(v => ValidatorSeats.Row(v.Address)!)
                    .OrderBy(r => r.AgedAtHeight).ThenBy(r => r.Address, StringComparer.Ordinal).Last();
                await Apply(1_050, Heartbeats(_old.Take(5)));
                await Apply(1_100);                                       // the second enters; the third's clock has run
                Assert.Equal(SeatState.Queued, ValidatorSeats.Row(third.Address)!.State);
                Assert.Equal(!rule, ValidatorSeats.Row(third.Address)!.Returning);
                // Joins as a new seat with its clock kept: only a whole exit time served as a seat clears it.
                Assert.Equal(rule ? 900 : (long?)null, ValidatorSeats.Row(third.Address)!.ExitClockFromHeight);
                await Apply(1_150, Heartbeats(_old.Take(5)));
                await Apply(1_200);                                       // the third, quiet in the queue
                var row = ValidatorSeats.Row(third.Address)!;
                if (rule)
                {
                    Assert.Equal(SeatState.Queued, row.State);            // a new join waiting for a sign of life, off the reference
                    Assert.False(row.Returning);
                    Assert.Equal(7, ValidatorSeats.SetAt(1_200)!.Reference);
                }
                else
                {
                    Assert.Equal(SeatState.Suspended, row.State);         // suspended back into the reference
                    Assert.Equal(8, ValidatorSeats.SetAt(1_200)!.Reference);
                }
            }
            finally { Globals.CeremonyLivenessHeight = prior; }
        }

        /// <summary>
        /// Three seats go quiet and out together: P drops by three while the reference falls only at the pace. One of them
        /// comes back on its running clock. Raised into the reference as a new seat, its return held the reference where it
        /// was, so seats taking turns through the queue kept it above P for good. From the height it is counted as it sits in
        /// P and the reference keeps falling at the pace.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASeatComingBackOnItsRunningClock_DoesNotRaiseTheReference_FromTheHeight(bool rule)
        {
            var prior = (Globals.CeremonyLivenessHeight, Globals.ClockedReturnReferenceHeight);
            try
            {
                Globals.CeremonyLivenessHeight = Seats;
                Globals.ClockedReturnReferenceHeight = rule ? Seats : long.MaxValue;
                await EightSeats();
                Globals.SeatSuspendedExitBlocks = 500;
                var gone = _old[7];
                SeatState State(V v) => ValidatorSeats.Row(v.Address)!.State;
                await Apply(850, Heartbeats(_old.Take(5)));
                await Apply(900);                                         // _old[5.._7] suspended, their clocks from 900
                var h = 950L;
                for (; State(gone) != SeatState.Out; h += 50) await Apply(h, Heartbeats(_old.Take(5)));
                Assert.All(_old.Skip(5).Take(3), v => Assert.Equal(SeatState.Out, State(v)));

                // It queues again and comes back into P, its clock still running.
                for (; State(gone) != SeatState.Seat; h += 50) await Apply(h, Heartbeats(_old.Take(5).Append(gone)));
                Assert.NotNull(ValidatorSeats.Row(gone.Address)!.ExitClockFromHeight);
                var entered = ValidatorSeats.Row(gone.Address)!.EnteredAtHeight;
                var before = ValidatorSeats.SetInForceAt(entered)!.Reference;   // the set before its return
                var at = ValidatorSeats.SetAt(entered)!;
                Assert.Equal(6, at.Members.Count);
                Assert.True(before > at.Members.Count, $"reference {before} before its return");
                var paced = before - ValidatorSeats.LeavesAt(at.Members.Count);
                Assert.Equal(rule ? Math.Max(at.Members.Count, paced) : paced + 1, at.Reference);
            }
            finally { (Globals.CeremonyLivenessHeight, Globals.ClockedReturnReferenceHeight) = prior; }
        }

        /// <summary>A seat that serves a whole exit time after it returned earns a fresh clock.</summary>
        [Fact]
        public async Task ASeatThatServesAWholeExitTime_HasItsClockCleared()
        {
            var prior = (Globals.CeremonyLivenessHeight, Globals.ExitClockTimeAwayHeight);
            try
            {
                Globals.CeremonyLivenessHeight = Globals.ExitClockTimeAwayHeight = Seats;
                await EightSeats();
                var silent = _old[7];
                await Apply(850, Heartbeats(_old.Take(7)));
                await Apply(900);
                Assert.Equal(900, ValidatorSeats.Row(silent.Address)!.ExitClockFromHeight);
                Assert.Equal(900, ValidatorSeats.Row(silent.Address)!.AwayClockFromHeight);
                await Apply(950, Heartbeats(_old.Take(8)));
                await Apply(1_000);
                Assert.Equal(SeatState.Seat, ValidatorSeats.Row(silent.Address)!.State);
                await Apply(1_050, Heartbeats(_old.Take(8)));
                await Apply(1_100, Heartbeats(_old.Take(8)));
                await Apply(1_150, Heartbeats(_old.Take(8)));
                await Apply(1_200);
                Assert.Null(ValidatorSeats.Row(silent.Address)!.ExitClockFromHeight);
                Assert.Null(ValidatorSeats.Row(silent.Address)!.AwayClockFromHeight);
            }
            finally { (Globals.CeremonyLivenessHeight, Globals.ExitClockTimeAwayHeight) = prior; }
        }

        /// <summary>
        /// A seat that went out and queues again keeps the clock of its earlier stint: it comes back into P, and once it goes
        /// quiet again it is out at the next change point after its suspension, not an exit time later. Cleared on its new
        /// join, seats taking turns through the queue each bought another exit time in the reference, and ceremonies stopped
        /// for good. Below the height no clock runs, and it waits its exit time from the new suspension as before.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASeatThatWentOut_QueuesAgainWithItsOldClock_AndGoingQuietAgainIsOutAtOnce(bool rule)
        {
            var prior = Globals.CeremonyLivenessHeight;
            try
            {
                Globals.CeremonyLivenessHeight = rule ? Seats : long.MaxValue;
                await EightSeats();
                Globals.SeatSuspendedExitBlocks = 500;                    // longer than the 300 quiet blocks a suspension takes
                var gone = _old[7];
                SeatState State() => ValidatorSeats.Row(gone.Address)!.State;
                await Apply(850, Heartbeats(_old.Take(7)));
                await Apply(900);                                         // suspended, clock from 900
                var h = 950L;
                for (; State() != SeatState.Out; h += 50) await Apply(h, Heartbeats(_old.Take(7)));
                Assert.Equal(rule ? 900 : (long?)null, ValidatorSeats.Row(gone.Address)!.ExitClockFromHeight);

                // It queues again and comes back into P, its clock kept.
                for (; State() != SeatState.Seat; h += 50) await Apply(h, Heartbeats(_old.Take(8)));
                Assert.Equal(rule ? 900 : (long?)null, ValidatorSeats.Row(gone.Address)!.ExitClockFromHeight);
                var entered = ValidatorSeats.Row(gone.Address)!.EnteredAtHeight;

                // Quiet again before it has served a whole exit time: suspended, then out at the next change point.
                for (; State() == SeatState.Seat; h += 50) await Apply(h, Heartbeats(_old.Take(7)));
                var suspendedAt = ValidatorSeats.Row(gone.Address)!.SuspendedAtHeight;
                Assert.Equal(SeatState.Suspended, State());
                Assert.True(suspendedAt - entered < Globals.SeatSuspendedExitBlocks);
                await Apply(suspendedAt + 50, Heartbeats(_old.Take(7)));
                await Apply(suspendedAt + 100, Heartbeats(_old.Take(7)));     // the next change point
                Assert.Equal(rule ? SeatState.Out : SeatState.Suspended, State());
                if (rule) Assert.Equal(7, ValidatorSeats.SetAt(suspendedAt + 100)!.Reference);
            }
            finally { Globals.CeremonyLivenessHeight = prior; }
        }

        /// <summary>
        /// A seat suspended at 900 that returns, enters, and is suspended again before it has served a whole exit time keeps
        /// its clock from 900: silent from there, it is out at 1,100 from the height, not 200 blocks after the later suspension.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASeatSuspendedAgainAfterItReturned_ExitsOnItsFirstSuspensionsClock_FromTheHeight(bool rule)
        {
            var prior = Globals.CeremonyLivenessHeight;
            try
            {
                Globals.CeremonyLivenessHeight = rule ? Seats : long.MaxValue;
                await EightSeats();
                var flapping = _old[7];
                await Apply(850, Heartbeats(_old.Take(7)));
                await Apply(900);                                         // suspended
                await Apply(950, Heartbeats(_old.Take(8)));
                await Apply(1_000, Heartbeats(_old.Take(7)));             // back in the queue
                var row = ValidatorSeats.Row(flapping.Address)!;
                // Suspended again (as at a later change point), its earlier clock kept.
                row.State = SeatState.Suspended;
                row.SuspendedAtHeight = 1_000;
                row.Returning = false;
                Data.DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(row);
                Assert.Equal(rule ? 900 : (long?)null, row.ExitClockFromHeight);
                await Apply(1_050, Heartbeats(_old.Take(7)));
                await Apply(1_100, Heartbeats(_old.Take(7)));
                var after = ValidatorSeats.Row(flapping.Address)!;
                Assert.Equal(rule ? SeatState.Out : SeatState.Suspended, after.State);
                if (!rule)
                {
                    await Apply(1_150, Heartbeats(_old.Take(7)));
                    await Apply(1_200, Heartbeats(_old.Take(7)));
                    Assert.Equal(SeatState.Out, ValidatorSeats.Row(flapping.Address)!.State);   // 200 after the later suspension
                }
            }
            finally { Globals.CeremonyLivenessHeight = prior; }
        }

        // ── From Globals.ExitClockTimeAwayHeight the clock counts the time away alone ───────────────────────

        /// <summary>
        /// Runs over the rules it builds on, all from the seats' start, with the clock's rule from <paramref name="from"/>. The exit
        /// time is 28 change points and a suspension comes after three quiet ones, as in production.
        /// </summary>
        private static async Task WithClockRule(long from, Func<Task> run)
        {
            var prior = (Globals.ExitClockTimeAwayHeight, Globals.CeremonyLivenessHeight, Globals.ClockedReturnReferenceHeight, Globals.KeptSeatsHoldJoinsHeight, Globals.SeatReturnsUnpacedHeight, Globals.FinalityEnforceHeight, ValidatorSeats.MaxSeats);
            try
            {
                Globals.ExitClockTimeAwayHeight = from;
                Globals.CeremonyLivenessHeight = Globals.ClockedReturnReferenceHeight = Globals.KeptSeatsHoldJoinsHeight = Globals.SeatReturnsUnpacedHeight = Seats;
                await run();
            }
            finally
            {
                (Globals.ExitClockTimeAwayHeight, Globals.CeremonyLivenessHeight, Globals.ClockedReturnReferenceHeight, Globals.KeptSeatsHoldJoinsHeight, Globals.SeatReturnsUnpacedHeight, Globals.FinalityEnforceHeight, ValidatorSeats.MaxSeats) = prior;
            }
        }

        private const long ExitTime = 2_800;

        /// <summary>The change points from <paramref name="first"/> to <paramref name="last"/>, a sign of life from <paramref name="live"/> before each.</summary>
        private static async Task ChangePoints(long first, long last, IEnumerable<V> live)
        {
            for (var h = first; h <= last; h += 100)
            {
                await Apply(h - 50, Heartbeats(live));
                await Apply(h);
            }
        }

        /// <summary>Eight seats, the last of them suspended at 900, back at 1,000 and a seat since, up to the change point <paramref name="until"/>.</summary>
        private async Task<V> OneBackFromASuspension(long until)
        {
            await EightSeats();
            Globals.SeatSuspendedExitBlocks = ExitTime;
            var seat = _old[7];
            await ChangePoints(700, 900, _old.Take(7));
            Assert.Equal(SeatState.Suspended, StateOf(seat));
            await ChangePoints(1_000, until, _old.Take(8));
            var row = ValidatorSeats.Row(seat.Address)!;
            Assert.Equal((SeatState.Seat, 1_000L, (long?)900L), (row.State, row.EnteredAtHeight, row.ExitClockFromHeight));
            return seat;
        }

        /// <summary>
        /// Suspended for a day, a seat again for 24 more, and then silent once more. The day away is all it has had of its exit
        /// time: it is out once the rest has run, not at the change point after its suspension. What was before the height is not
        /// counted, also when it is suspended there. The reference counts it for as long as it did: key ceremonies wait no longer.
        /// </summary>
        [Theory]
        [InlineData(Seats, 6_400)]
        [InlineData(3_700, 6_500)]                                        // from the change point that suspends it again
        [InlineData(3_701, 6_500)]                                        // from when it is suspended
        [InlineData(3_801, 3_800)]
        [InlineData(long.MaxValue, 3_800)]
        public Task ASeatSilentAgainAfterWeeksOfService_HasTheRestOfItsExitTime_FromTheHeight(long from, long outAt) => WithClockRule(from, async () =>
        {
            var seat = await OneBackFromASuspension(until: 3_400);
            await ChangePoints(3_500, 3_700, _old.Take(7));
            var row = ValidatorSeats.Row(seat.Address)!;
            Assert.Equal((SeatState.Suspended, (long?)900L), (row.State, row.ExitClockFromHeight));
            Assert.Equal(from == Seats ? 900 + 2_700 : from == 3_700 ? 3_700 : null, row.AwayClockFromHeight);
            if (from > 3_700)                                             // a field no older version writes
                Assert.False(DbContext.DB_BtcAttest.GetCollection(ValidatorSeats.Collection).FindById(seat.Address).ContainsKey(nameof(ValidatorSeatRow.AwayClockFromHeight)));

            await ChangePoints(3_800, 3_800, _old.Take(7));
            Assert.Equal(7, ValidatorSeats.SetAt(3_800)!.Reference);
            Assert.False(ValidatorSeats.CeremoniesStoppedAt(3_801));
            await ChangePoints(3_900, outAt - 100, _old.Take(7));
            Assert.Equal(outAt > 3_800 ? SeatState.Suspended : SeatState.Out, StateOf(seat));
            await ChangePoints(Math.Max(outAt, 3_900), Math.Max(outAt, 3_900), _old.Take(7));
            Assert.Equal(SeatState.Out, StateOf(seat));
        });

        /// <summary>
        /// However a seat's absences are cut up, they get one exit time together: what it serves in between stops the clock and
        /// gives nothing back. Out and back on that clock, it is out again at the change point after its next suspension.
        /// </summary>
        [Theory]
        [InlineData(2, 1)]
        [InlineData(9, 1)]
        [InlineData(5, 20)]
        public Task ASeatsAbsences_GetOneExitTimeTogether(int away, int serves) => WithClockRule(Seats, async () =>
        {
            await EightSeats();
            Globals.SeatSuspendedExitBlocks = ExitTime;
            var seat = _old[7];
            var (at, absent) = (600L, 0);
            async Task Next(bool live)
            {
                await ChangePoints(at += 100, at, _old.Take(live ? 8 : 7));
                if (StateOf(seat) == SeatState.Suspended) absent++;
            }
            while (StateOf(seat) != SeatState.Out)
            {
                while (StateOf(seat) == SeatState.Seat) await Next(live: false);
                for (var i = 1; i < away && StateOf(seat) != SeatState.Out; i++) await Next(live: false);
                if (StateOf(seat) == SeatState.Out) break;
                for (var i = 0; i < serves; i++) await Next(live: true);
                Assert.Equal(SeatState.Seat, StateOf(seat));
                Assert.True(absent <= 28, $"absent at {absent} change points");
            }
            Assert.InRange(absent, 28, 29);                               // 29: used up just as it came back, and one suspension more

            while (StateOf(seat) != SeatState.Seat) await Next(live: true);
            while (StateOf(seat) == SeatState.Seat) await Next(live: false);
            Assert.Equal(SeatState.Suspended, StateOf(seat));
            await Next(live: false);
            Assert.Equal(SeatState.Out, StateOf(seat));
        });

        /// <summary>
        /// A finality outage starts no exit clock, and it is no reason to let a running one count the time served either: the seat it
        /// suspends keeps the rest of its exit time, and comes back as the seat it was. One it suspends for the first time has no clock.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task ASeatAFinalityOutageSuspends_KeepsTheRestOfItsExitTime_FromTheHeight(bool rule) => WithClockRule(rule ? Seats : long.MaxValue, async () =>
        {
            var seat = await OneBackFromASuspension(until: 3_500);
            var db = DbContext.DB_BtcAttest;
            db.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Upsert(new FinalityCheckpointRow { Epoch = 0, Hash = "h0", Justified = true, Final = true });
            foreach (var v in _old.Take(6))
                db.GetCollection<FinalityVoteRow>(Finality.VotesCollection).Upsert(new FinalityVoteRow { Id = v.Address, Voter = v.Address, TargetEpoch = 1_000_000, Counted = true });
            Globals.FinalityEnforceHeight = 3_600;
            ValidatorSeats.OnBlockStart(3_600);
            Globals.FinalityEnforceHeight = long.MaxValue;
            var row = ValidatorSeats.Row(seat.Address)!;
            Assert.Equal((SeatState.Suspended, true), (row.State, row.SuspendedForFinality));
            Assert.Equal((900, rule ? 900 + 2_600 : null), (row.ExitClockFromHeight, row.AwayClockFromHeight));
            var first = ValidatorSeats.Row(_old[6].Address)!;
            Assert.Equal((SeatState.Suspended, (long?)null, (long?)null), (first.State, first.ExitClockFromHeight, first.AwayClockFromHeight));

            await ChangePoints(3_700, 3_700, _old.Take(7));
            Assert.Equal(rule ? SeatState.Suspended : SeatState.Out, StateOf(seat));
            await ChangePoints(3_800, 3_800, _old.Take(8));
            row = ValidatorSeats.Row(seat.Address)!;
            Assert.Equal((SeatState.Seat, rule ? 3_500 : null), (row.State, row.AwayClockFromHeight));
        });

        /// <summary>
        /// A returning seat gone quiet in the queue is suspended again from there. Its time away starts then when none runs; one that
        /// runs is moved on by the time it was back, from when it queued to its last sign of life. Past its exit clock it is not back in
        /// the reference by it.
        /// </summary>
        [Theory]
        [InlineData(true, null, 1_000, 1_300, ExitTime)]
        [InlineData(false, null, 1_000, 1_300, ExitTime)]
        [InlineData(false, 800L, 1_000, 899, ExitTime)]
        [InlineData(false, 800L, 1_100, 800, ExitTime)]                   // no sign of life since it queued
        [InlineData(false, 800L, 1_000, 899, 400)]                        // its exit clock, from 900, has passed
        public Task AReturningSeatPassedOverInTheQueue_IsAwayFromItsLastSignOfLife(bool forFinality, long? since, long queued, long awayFrom, long exitTime) => WithClockRule(Seats, async () =>
        {
            await EightSeats();
            Globals.SeatSuspendedExitBlocks = exitTime;
            var row = ValidatorSeats.Row(_old[7].Address)!;
            (row.State, row.Returning, row.SuspendedForFinality) = (SeatState.Queued, true, forFinality);
            (row.SuspendedAtHeight, row.QueuedAtHeight, row.LastSignOfLifeHeight, row.AwayClockFromHeight) = (900, queued, 1_099, since);   // stale: 201 blocks old at 1,300
            DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(row);
            await Apply(1_300);
            row = ValidatorSeats.Row(_old[7].Address)!;
            Assert.Equal((SeatState.Suspended, 1_300L, (long?)awayFrom), (row.State, row.SuspendedAtHeight, row.AwayClockFromHeight));
            Assert.Equal(exitTime == ExitTime, ValidatorSeats.CountsInReference(row, 1_300));
        });

        /// <summary>
        /// Four seats suspended again, their exit clocks passed, are back together. They enter P one a change point, as they did, and
        /// are not counted in the reference until then; but each is still a seat on its way back, and its wait is no time away, however
        /// short the rest of its exit time is.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task SeatsPastTheirExitClocks_TakeTurnsToComeBack_AndTheWaitIsNoTimeAway(bool rule) => WithClockRule(rule ? Seats : long.MaxValue, async () =>
        {
            await EightSeats();
            Globals.SeatSuspendedExitBlocks = ExitTime;
            ValidatorSeats.MaxSeats = 8;                                  // P is full with them: from the height their places are kept
            var four = _old.Skip(4).Take(4).ToList();
            var others = _old.Take(4).ToList();
            await ChangePoints(700, 900, others);
            await ChangePoints(1_000, 3_400, _old.Take(8));
            await ChangePoints(3_500, 3_700, others);
            Assert.All(four, v => Assert.Equal((SeatState.Suspended, 3_700L), (StateOf(v), ValidatorSeats.Row(v.Address)!.SuspendedAtHeight)));
            if (rule) Globals.SeatSuspendedExitBlocks = 300;              // 200 of it used up at 3,800, when they are back
            for (var (h, back) = (3_800L, 1); back <= 4; h += 100, back++)
            {
                await ChangePoints(h, h, _old.Take(8));
                Assert.Equal((4 + back, back == 1 ? 7 : 4 + back), (Members(h).Count, ValidatorSeats.SetAt(h)!.Reference));   // it falls by one at a time
                var waiting = four.Select(v => ValidatorSeats.Row(v.Address)!).Where(r => r.State != SeatState.Seat).ToList();
                Assert.Equal(4 - back, waiting.Count);
                Assert.All(waiting, r => Assert.Equal((SeatState.Queued, rule, 3_800L), (r.State, ValidatorSeats.InReference(r), r.QueuedAtHeight)));
            }
        });

        /// <summary>
        /// A seat that was suspended once leaves for good, declaring S3C or with its bond, and comes back once its stake is aged anew.
        /// Those weeks are no absence: silent again, it has a whole exit time. Its exit clock runs on, so the reference does not
        /// count it meanwhile.
        /// </summary>
        [Theory]
        [InlineData("S3C", true)]
        [InlineData("S3C", false)]
        [InlineData("bond", true)]
        [InlineData("bond", false)]
        public Task ASeatWhoseStakeWasAgedAnew_HasItsWholeExitTime_FromTheHeight(string leaves, bool rule) => WithClockRule(rule ? Seats : long.MaxValue, async () =>
        {
            var seat = await OneBackFromASuspension(until: 1_200);
            var others = _old.Take(7).ToList();
            await Apply(1_210, LifecycleTx(seat, leaves == "S3C" ? TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT : TransactionType.VBTC_V2_VALIDATOR_EXIT, isS3C: leaves == "S3C"));
            await ChangePoints(1_300, 1_300, others);
            Assert.Equal(SeatState.Out, StateOf(seat));
            Assert.Equal(900, ValidatorSeats.Row(seat.Address)!.ExitClockFromHeight);

            var at = 1_300L;
            if (leaves == "bond")
            {
                // The wait of its exit, and then a new bond.
                at += (ValidatorBond.MostWaitAfter(1_300) / 100 + 1) * 100;
                Globals.SeatSuspendBlocks = at;                           // the others stay seats over the heights left out here
                await Apply(at, Heartbeats(others));
                Globals.SeatSuspendBlocks = 300;
            }
            await Apply(at + 10, LifecycleTx(seat, TransactionType.VBTC_V2_VALIDATOR_REGISTER));
            for (; StateOf(seat) != SeatState.Seat; Assert.True(at < 100_000)) await ChangePoints(at += 100, at, _old.Take(8));
            var row = ValidatorSeats.Row(seat.Address)!;
            Assert.True(row.EnteredAtHeight - 1_300 >= Globals.SeatAgeBlocks);
            Assert.Equal((900, (long?)null), (row.ExitClockFromHeight, row.AwayClockFromHeight));

            for (; StateOf(seat) == SeatState.Seat; ) await ChangePoints(at += 100, at, others);
            var suspendedAt = at;
            Assert.Equal((SeatState.Suspended, rule ? suspendedAt : null), (StateOf(seat), ValidatorSeats.Row(seat.Address)!.AwayClockFromHeight));
            Globals.SeatSuspendedExitBlocks = 500;                        // its exit clock has run this long either way
            for (; StateOf(seat) == SeatState.Suspended; ) await ChangePoints(at += 100, at, others);
            Assert.Equal(rule ? suspendedAt + 500 : suspendedAt + 100, at);
            Assert.Equal(7, ValidatorSeats.SetAt(suspendedAt + 100)!.Reference);
        });

        /// <summary>
        /// The rule says how long a seat that is away keeps its place, and nothing else: with it and without it the same signs of life
        /// and slashes give the same P, the same reference, and so the same ceremony stop, at every change point, new seats joining
        /// too. (One that goes quiet while it waits its turn queues again behind the others, so here those that wait do not. No
        /// outage, and room in P: see the tests below for those.)
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public Task PAndTheReference_AreTheSameWithTheRuleAsWithout(int seed) => WithClockRule(long.MaxValue, () =>
        {
            var priorBurn = Globals.SlashBurnHeight;
            var priorRepair = Globals.TrustModelRepairHeight;
            try
            {
                Globals.SlashBurnHeight = Globals.TrustModelRepairHeight = Seats;
                (Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks) = (300, ExitTime);
                var chance = new Random(seed);
                var (stopped, kept, ejected) = (0, 0, 0);
                for (var round = 0; round < 6; round++)
                {
                    var all = Enumerable.Range(0, chance.Next(8, 40)).Select(i => $"x{i:000}").ToList();
                    var joining = Enumerable.Range(0, 4).ToDictionary(i => $"y{i}", _ => chance.Next(1, 200));
                    using var with = SeatsIn(all, joining.Keys);
                    using var without = SeatsIn(all, joining.Keys);
                    // Some are away together, others each on its own.
                    var (together, quietUntil, groupQuietUntil) = (chance.Next(all.Count / 2), all.ToDictionary(a => a, _ => 0), 0);
                    for (var k = 1; k <= 200; k++)
                    {
                        var h = Seats + k * 100;
                        if (k > groupQuietUntil + 3 && chance.Next(12) == 0) groupQuietUntil = k + chance.Next(3, 32);
                        for (var i = 0; i < all.Count; i++)
                        {
                            if (k > quietUntil[all[i]] && chance.Next(40) == 0) quietUntil[all[i]] = k + chance.Next(3, 32);
                            if ((k <= quietUntil[all[i]] || (i < together && k <= groupQuietUntil)) && ValidatorSeats.Row(all[i], without)!.State != SeatState.Queued) continue;
                            foreach (var db in new[] { with, without }) ValidatorSeats.NoteSignOfLife(all[i], h - 50, db);
                        }
                        foreach (var joins in joining.Where(j => k >= j.Value).Select(j => j.Key))
                            foreach (var db in new[] { with, without }) ValidatorSeats.NoteSignOfLife(joins, h - 50, db);
                        if (chance.Next(50) == 0)
                        {
                            var slashed = all[chance.Next(all.Count)];
                            foreach (var db in new[] { with, without })
                            {
                                var bond = ValidatorBond.Row(slashed, db)!;
                                if (bond.SlashedAtHeight == null && db == with) ejected++;
                                bond.SlashedAtHeight ??= h - 20;
                                db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Update(bond);
                            }
                        }
                        Globals.ExitClockTimeAwayHeight = Seats;
                        ValidatorSeats.OnBlockStart(h, with);
                        Globals.ExitClockTimeAwayHeight = long.MaxValue;
                        ValidatorSeats.OnBlockStart(h, without);
                        var (a, b) = (ValidatorSeats.SetAt(h, with)!, ValidatorSeats.SetAt(h, without)!);
                        Assert.True(a.Reference == b.Reference && a.Members.SequenceEqual(b.Members),
                            $"round {round}, change point {k}: P {a.Members.Count} of {a.Reference}, without the rule {b.Members.Count} of {b.Reference}");
                        if (ValidatorSeats.CeremoniesStoppedAt(h + 1, with)) stopped++;
                        kept += ValidatorSeats.AllRows(with).Count(ValidatorSeats.InReference) - ValidatorSeats.AllRows(without).Count(ValidatorSeats.InReference);
                    }
                }
                Assert.True(stopped > 100 && kept > 100 && ejected > 5, $"stopped {stopped}, kept {kept}, ejected {ejected}");
            }
            finally { (Globals.SlashBurnHeight, Globals.TrustModelRepairHeight) = (priorBurn, priorRepair); }
            return Task.CompletedTask;
        });

        /// <summary>
        /// One of four seats suspended together is slashed before the next change point, where their exit clocks have passed: at that
        /// change point, or already when they were suspended. The reference still counted it, so it falls by it at once, beside the
        /// one it falls by at the pace.
        /// </summary>
        [Theory]
        [InlineData(true, 3_600)]
        [InlineData(true, 3_700)]
        [InlineData(false, 3_600)]
        [InlineData(false, 3_700)]
        public Task ASlashedSeat_IsOffTheReferenceAtOnce_AlsoAsItsExitClockPasses(bool rule, long suspendedAt) => WithClockRule(rule ? Seats : long.MaxValue, () =>
        {
            var priorBurn = Globals.SlashBurnHeight;
            try
            {
                Globals.SlashBurnHeight = Seats;
                (Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks) = (300, ExitTime);
                var all = Enumerable.Range(0, 8).Select(i => $"x{i:000}").ToList();
                using var db = SeatsIn(all);
                To(db, 900, all.Take(4));
                To(db, suspendedAt - 300, all);
                To(db, suspendedAt, all.Take(4));
                Assert.All(all.Skip(4), a => Assert.Equal((SeatState.Suspended, suspendedAt, (long?)900), (ValidatorSeats.Row(a, db)!.State, ValidatorSeats.Row(a, db)!.SuspendedAtHeight, ValidatorSeats.Row(a, db)!.ExitClockFromHeight)));
                Assert.Equal(8, ValidatorSeats.SetAt(suspendedAt, db)!.Reference);

                var bond = ValidatorBond.Row(all[7], db)!;
                bond.SlashedAtHeight = suspendedAt + 80;
                db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Update(bond);
                To(db, suspendedAt + 100, all.Take(4));
                Assert.Equal(6, ValidatorSeats.SetAt(suspendedAt + 100, db)!.Reference);
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(all[7], db)!.State);
            }
            finally { Globals.SlashBurnHeight = priorBurn; }
            return Task.CompletedTask;
        });

        /// <summary>
        /// A new seat waits while the Base list keeps a seat a finality outage suspended, but not for one past its exit clock, which
        /// the reference no longer counts. That one is silent on and still has its seat.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task ANewSeat_DoesNotWaitForAKeptSeatPastItsExitClock(bool rule) => WithClockRule(rule ? Seats : long.MaxValue, () =>
        {
            var priorRepair = Globals.TrustModelRepairHeight;
            try
            {
                Globals.TrustModelRepairHeight = Seats;
                (Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks) = (300, ExitTime);
                var all = Enumerable.Range(0, 8).Select(i => $"x{i:000}").ToList();
                using var db = SeatsIn(all, new[] { "y" });
                To(db, 900, all.Take(7));
                To(db, 3_500, all);
                db.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Insert(new FinalityCheckpointRow { Epoch = 0, Hash = "h0", Justified = true, Final = true });
                db.GetCollection<FinalityVoteRow>(Finality.VotesCollection).Insert(all.Take(7).Select(a => new FinalityVoteRow { Id = a, Voter = a, TargetEpoch = 1_000_000, Counted = true }));
                Globals.FinalityEnforceHeight = 3_600;
                To(db, 3_600, all.Take(7).Append("y"));
                Globals.FinalityEnforceHeight = long.MaxValue;
                var kept = ValidatorSeats.Row(all[7], db)!;
                Assert.Equal((SeatState.Suspended, true, (long?)900), (kept.State, kept.SuspendedForFinality, kept.ExitClockFromHeight));
                Assert.Equal(SeatState.Queued, ValidatorSeats.Row("y", db)!.State);

                To(db, 3_700, all.Take(7).Append("y"));
                Assert.Equal(SeatState.Seat, ValidatorSeats.Row("y", db)!.State);
                Assert.Equal(rule, ValidatorSeats.InReference(ValidatorSeats.Row(all[7], db)!));
            }
            finally { Globals.TrustModelRepairHeight = priorRepair; }
            return Task.CompletedTask;
        });

        /// <summary>
        /// The set is full, and a new seat waits. The place of one that is away past its exit clock is kept while it has its seat, and
        /// it is back in it at its first change point with a sign of life. Without the rule the new seat has it by then.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task InAFullP_ThePlaceOfASeatPastItsExitClockIsKept_FromTheHeight(bool rule) => WithClockRule(rule ? Seats : long.MaxValue, () =>
        {
            ValidatorSeats.MaxSeats = 8;
            (Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks) = (300, ExitTime);
            var all = Enumerable.Range(0, 8).Select(i => $"x{i:000}").ToList();
            using var db = SeatsIn(all, new[] { "y" });
            To(db, 900, all.Take(7));
            To(db, 3_400, all);
            To(db, 3_900, all.Take(7).Append("y"));
            Assert.Equal(rule ? (SeatState.Suspended, SeatState.Queued) : (SeatState.Out, SeatState.Seat), (ValidatorSeats.Row(all[7], db)!.State, ValidatorSeats.Row("y", db)!.State));
            To(db, 4_000, all.Append("y"));
            Assert.Equal(rule ? all : all.Take(7).Append("y"), ValidatorSeats.SetAt(4_000, db)!.Members);
            return Task.CompletedTask;
        });

        /// <summary>
        /// Where every return takes its turn (below SeatReturnsUnpacedHeight), the seats the reference counts come back before those
        /// past their exit clocks, as they did, so the ceremony stop ends when it did.
        /// </summary>
        [Fact]
        public Task SeatsTheReferenceCounts_ComeBackBeforeThosePastTheirExitClocks() => WithClockRule(long.MaxValue, () =>
        {
            Globals.SeatReturnsUnpacedHeight = long.MaxValue;
            (Globals.SeatSuspendBlocks, Globals.SeatSuspendedExitBlocks) = (300, ExitTime);
            var all = Enumerable.Range(0, 12).Select(i => $"x{i:000}").ToList();
            using var with = SeatsIn(all);
            using var without = SeatsIn(all);
            void Both(long last, IEnumerable<string> live)
            {
                Globals.ExitClockTimeAwayHeight = Seats;
                To(with, last, live);
                Globals.ExitClockTimeAwayHeight = long.MaxValue;
                To(without, last, live);
            }
            Both(900, all.Skip(4));
            Both(3_400, all);
            Both(3_800, all.Skip(4).Take(6));                             // the last two are silent for the first time
            for (var h = 3_900L; h <= 4_400; h += 100)
            {
                Both(h, all);
                var (a, b) = (ValidatorSeats.SetAt(h, with)!, ValidatorSeats.SetAt(h, without)!);
                Assert.Equal((b.Reference, string.Join(",", b.Members)), (a.Reference, string.Join(",", a.Members)));
                if (h == 4_000) Assert.Equal(all.Skip(4), a.Members);
            }
            Assert.Equal(all, ValidatorSeats.SetAt(4_400, with)!.Members);
            return Task.CompletedTask;
        });

        /// <summary>The change points up to <paramref name="last"/> on <paramref name="db"/>, a sign of life from <paramref name="live"/> before each.</summary>
        private static void To(LiteDB.LiteDatabase db, long last, IEnumerable<string> live)
        {
            for (var h = db.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Max(x => x.ChangePointHeight) + 100; h <= last; h += 100)
            {
                foreach (var a in live) ValidatorSeats.NoteSignOfLife(a, h - 50, db);
                ValidatorSeats.OnBlockStart(h, db);
            }
        }

        /// <summary>The seats' tables as they stand after their first change point, every address a seat, and the aged bonds of <paramref name="joining"/>.</summary>
        private static LiteDB.LiteDatabase SeatsIn(List<string> addresses, IEnumerable<string>? joining = null)
        {
            var db = new LiteDB.LiteDatabase(new MemoryStream());
            var rows = addresses.Select(a => new ValidatorSeatRow { Address = a, State = SeatState.Seat, EnteredAtHeight = Seats, AgedAtHeight = 1 + Globals.SeatAgeBlocks, BondFundedSinceHeight = 1, LastSignOfLifeHeight = Seats - 10 });
            db.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Insert(rows.Append(new ValidatorSeatRow { Address = ValidatorSeats.SeededMarkerForTests, EnteredAtHeight = Seats })
                .Concat((joining ?? Array.Empty<string>()).Select(a => new ValidatorSeatRow { Address = a })));
            db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Insert(addresses.Concat(joining ?? Array.Empty<string>()).Select(a => new ValidatorBondRow { Address = a, BondedAtHeight = 1, FundedSinceHeight = 1 }));
            db.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Insert(new SeatSetRow { ChangePointHeight = Seats, Members = addresses, Reference = addresses.Count });
            return db;
        }

        /// <summary>
        /// Seats that take turns to be away keep key ceremonies stopped for one exit time from the first suspension, with the rule as
        /// without it, and the stop does not start again.
        /// </summary>
        [Theory]
        [InlineData(19, 3, true)]
        [InlineData(19, 3, false)]
        [InlineData(20, 5, true)]
        [InlineData(20, 5, false)]
        public Task SeatsTakingTurnsToBeAway_StopKeyCeremoniesNoLongerThanBefore(int count, int turning, bool rule) => WithClockRule(rule ? Seats : long.MaxValue, async () =>
        {
            var more = Enumerable.Range(0, count - 10).Select(_ => NewKey()).ToList();
            var h = 160L;
            foreach (var v in more) { Mine(v, TransactionType.VBTC_V2_VALIDATOR_REGISTER, h++); Fund(v, Stake + 10M); }
            var all = _old.Concat(more).ToList();
            Globals.SeatSuspendBlocks = 300;
            Globals.SeatSuspendedExitBlocks = ExitTime;
            await BondEveryone();
            h = 560;
            foreach (var v in all) Mine(v, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h++);
            await Apply(Seats);
            Assert.Equal(count, Members(Seats).Count);

            // A seat is suspended at the third change point without a sign of life, and back at the first one with it.
            var shifts = new[] { new[] { (From: 4, To: 32) }, new[] { (From: 4, To: 18), (From: 32, To: 46) }, new[] { (From: 18, To: 46) } };
            bool Alive(int i, int k) => turning == 3 ? !shifts[i].Any(a => k > a.From - 3 && k < a.To) : k % 3 == 0 && (k / 3 + 5 - i) % 5 < 2;
            var (longest, run, total) = (0, 0, 0);
            for (var k = 0; k < 80; k++)
            {
                await ChangePoints(700 + k * 100, 700 + k * 100, all.Take(count - turning).Concat(all.Skip(count - turning).Where((_, i) => Alive(i, k))));
                run = ValidatorSeats.CeremoniesStoppedAt(701 + k * 100) ? run + 1 : 0;
                longest = Math.Max(longest, run);
                if (run > 0) total++;
            }
            Assert.Equal(29, longest);
            Assert.Equal(longest, total);                                 // it does not start again
        });
    }
}
