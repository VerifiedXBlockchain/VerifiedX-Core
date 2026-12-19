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
                Assert.Null(ValidatorSeats.Row(third.Address)!.ExitClockFromHeight);   // a new join starts a fresh clock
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

        /// <summary>A seat that went out and queues again is a new seat: no clock from its earlier stint is carried over.</summary>
        [Fact]
        public async Task ASeatThatWentOut_QueuesAgainWithoutItsOldClock()
        {
            var prior = Globals.CeremonyLivenessHeight;
            try
            {
                Globals.CeremonyLivenessHeight = Seats;
                await EightSeats();
                var gone = _old[7];
                await Apply(850, Heartbeats(_old.Take(7)));
                await Apply(900);                                         // suspended, clock from 900
                for (var h = 950L; h <= 1_100; h += 50) await Apply(h, Heartbeats(_old.Take(7)));
                Assert.Equal(SeatState.Out, ValidatorSeats.Row(gone.Address)!.State);
                Assert.Equal(900, ValidatorSeats.Row(gone.Address)!.ExitClockFromHeight);
                await Apply(1_150, Heartbeats(_old.Take(8)));
                await Apply(1_200, Heartbeats(_old.Take(7)));
                var row = ValidatorSeats.Row(gone.Address)!;
                Assert.NotEqual(SeatState.Out, row.State);
                Assert.Null(row.ExitClockFromHeight);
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
