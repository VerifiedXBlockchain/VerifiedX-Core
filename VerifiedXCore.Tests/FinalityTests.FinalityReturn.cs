using System;
using System.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.TrustModelRepairHeight a seat suspended for a finality outage comes back at the next change point without
    /// the join pace (it is still in the reference count, so no new stake enters P by it). A seat suspended for its own
    /// silence, and every new seat, keep the pace. Below the height every return takes its turn, as before.
    /// </summary>
    public partial class FinalityTests
    {
        private const long ReturnChangePoint = 10_500;

        /// <summary>Seat 0 in P; seats 1 to 3 queued on their return, each with a recent sign of life.</summary>
        private void ReturningSeats(bool forFinality)
        {
            SeatRows(ReturnChangePoint - 50);
            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
            foreach (var s in _seats.Skip(1))
            {
                var row = rows.FindById(s.Address)!;
                row.State = SeatState.Queued;
                row.Returning = true;
                row.QueuedAtHeight = ReturnChangePoint - 600;
                row.SuspendedAtHeight = ReturnChangePoint - 1_200;
                row.SuspendedForFinality = forFinality;
                rows.Upsert(row);
            }
        }

        private int SeatsInP() => _seats.Count(s => ValidatorSeats.Row(s.Address)!.State == SeatState.Seat);

        [Fact]
        public void FromTheRepairHeight_SeatsSuspendedForAFinalityOutage_ReturnAtOnce()
        {
            var prior = (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight);
            try
            {
                Globals.SeatSuspendBlocks = 100_000;
                Globals.FinalityEnforceHeight = long.MaxValue; // no outage at this change point
                Globals.TrustModelRepairHeight = ReturnChangePoint;
                ReturningSeats(forFinality: true);
                Assert.Equal(1, ValidatorSeats.JoinsAt(1));

                ValidatorSeats.OnBlockStart(ReturnChangePoint);
                Assert.Equal(_seats.Count, SeatsInP());
                Assert.Equal(_seats.Count, ValidatorSeats.SetAt(ReturnChangePoint)!.Members.Count);
            }
            finally { (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight) = prior; }
        }

        /// <summary>
        /// Returns outside the pace leave the pace's allowance to the rest of the queue: with seats 1 and 2 returning from the
        /// outage and seat 3 a new join, all three enter at one change point where JoinsAt(1) = 1.
        /// </summary>
        [Fact]
        public void ReturnsOutsideThePace_LeaveThePacedJoinForTheRestOfTheQueue()
        {
            var prior = (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight);
            try
            {
                Globals.SeatSuspendBlocks = 100_000;
                Globals.FinalityEnforceHeight = long.MaxValue;
                Globals.TrustModelRepairHeight = ReturnChangePoint;
                ReturningSeats(forFinality: true);
                var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
                var joiner = rows.FindById(_seats[3].Address)!;
                joiner.Returning = false;
                joiner.SuspendedForFinality = false;
                joiner.SuspendedAtHeight = 0;
                rows.Upsert(joiner);

                ValidatorSeats.OnBlockStart(ReturnChangePoint);
                Assert.Equal(_seats.Count, SeatsInP());
                Assert.Equal(ReturnChangePoint, ValidatorSeats.Row(_seats[3].Address)!.EnteredAtHeight);
            }
            finally { (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight) = prior; }
        }

        /// <summary>Returns outside the pace still stop at MaxSeats: P is never larger than the seats a key can hold.</summary>
        [Fact]
        public void ReturnsOutsideThePace_StopAtMaxSeats()
        {
            var prior = (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight, ValidatorSeats.MaxSeats);
            try
            {
                Globals.SeatSuspendBlocks = 100_000;
                Globals.FinalityEnforceHeight = long.MaxValue;
                Globals.TrustModelRepairHeight = ReturnChangePoint;
                ValidatorSeats.MaxSeats = 3;
                ReturningSeats(forFinality: true);

                ValidatorSeats.OnBlockStart(ReturnChangePoint);
                Assert.Equal(3, SeatsInP());
                Assert.Equal(3, ValidatorSeats.SetAt(ReturnChangePoint)!.Members.Count);
            }
            finally { (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight, ValidatorSeats.MaxSeats) = prior; }
        }

        [Fact]
        public void SeatsSuspendedForTheirOwnSilence_StillReturnAtThePace()
        {
            var prior = (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight);
            try
            {
                Globals.SeatSuspendBlocks = 100_000;
                Globals.FinalityEnforceHeight = long.MaxValue;
                Globals.TrustModelRepairHeight = ReturnChangePoint;
                ReturningSeats(forFinality: false);

                ValidatorSeats.OnBlockStart(ReturnChangePoint);
                Assert.Equal(2, SeatsInP()); // seat 0 and one return: JoinsAt(1) = 1
            }
            finally { (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight) = prior; }
        }

        [Fact]
        public void BelowTheRepairHeight_EveryReturnTakesItsTurn()
        {
            var prior = (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight);
            try
            {
                Globals.SeatSuspendBlocks = 100_000;
                Globals.FinalityEnforceHeight = long.MaxValue;
                Globals.TrustModelRepairHeight = ReturnChangePoint + 1;
                ReturningSeats(forFinality: true);

                ValidatorSeats.OnBlockStart(ReturnChangePoint);
                Assert.Equal(2, SeatsInP());
            }
            finally { (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight) = prior; }
        }

        /// <summary>
        /// A seat suspended for the outage that then shows no sign of life is suspended again for that silence when its turn
        /// comes: from there it returns at the pace like any silent seat.
        /// </summary>
        [Fact]
        public void AStaleReturningSeat_IsSuspendedAgainForSilence_AndLosesItsPlaceOutsideThePace()
        {
            var prior = (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight);
            try
            {
                Globals.SeatSuspendBlocks = 100_000;
                Globals.FinalityEnforceHeight = long.MaxValue;
                Globals.TrustModelRepairHeight = ReturnChangePoint;
                ReturningSeats(forFinality: true);
                var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
                var stale = rows.FindById(_seats[3].Address)!;
                stale.LastSignOfLifeHeight = 0; // no sign of life within the admit window
                rows.Upsert(stale);

                ValidatorSeats.OnBlockStart(ReturnChangePoint);
                Assert.Equal(_seats.Count - 1, SeatsInP());
                var again = ValidatorSeats.Row(_seats[3].Address)!;
                Assert.Equal(SeatState.Suspended, again.State);
                Assert.False(again.SuspendedForFinality);
            }
            finally { (Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight, Globals.FinalityEnforceHeight) = prior; }
        }
    }
}
