using System;
using System.Linq;
using System.Threading.Tasks;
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
            var prior = Globals.CeremonyLivenessHeight;
            try
            {
                Globals.CeremonyLivenessHeight = Seats;
                await EightSeats();
                var silent = _old[7];
                await Apply(850, Heartbeats(_old.Take(7)));
                await Apply(900);
                Assert.Equal(900, ValidatorSeats.Row(silent.Address)!.ExitClockFromHeight);
                await Apply(950, Heartbeats(_old.Take(8)));
                await Apply(1_000);
                Assert.Equal(SeatState.Seat, ValidatorSeats.Row(silent.Address)!.State);
                await Apply(1_050, Heartbeats(_old.Take(8)));
                await Apply(1_100, Heartbeats(_old.Take(8)));
                await Apply(1_150, Heartbeats(_old.Take(8)));
                await Apply(1_200);
                Assert.Null(ValidatorSeats.Row(silent.Address)!.ExitClockFromHeight);
            }
            finally { Globals.CeremonyLivenessHeight = prior; }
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
    }
}
