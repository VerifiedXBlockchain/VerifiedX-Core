using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From FinalityEnforceHeight a third of P offline does not freeze finality for the three days of the plain suspension:
    /// at the first change point after finality has stalled 24 epochs, seats with no counted vote since the last final
    /// checkpoint are suspended for finality and leave the voters, so the seats still voting finalize. A carried vote is a
    /// sign of life.
    /// </summary>
    public partial class FinalityTests
    {
        private void SeatRows(long signOfLife)
        {
            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
            rows.Upsert(new ValidatorSeatRow { Address = ValidatorSeats.SeededMarkerForTests, EnteredAtHeight = 500 });
            foreach (var s in _seats)
                rows.Upsert(new ValidatorSeatRow { Address = s.Address, State = SeatState.Seat, EnteredAtHeight = 500, AgedAtHeight = 1, BondFundedSinceHeight = 1, LastSignOfLifeHeight = signOfLife });
        }

        [Fact]
        public async Task AnOutageCounts_AfterTwentyFourEpochsWithoutANewFinalCheckpoint_AndAVoteIsASignOfLife()
        {
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                Globals.FinalityEnforceHeight = 600;
                SeatRows(400);
                await ApplyThrough(621);
                Assert.Null(Finality.OutageSince(839));
                Assert.Equal(60L, Finality.OutageSince(840));

                await Apply(622, VotesTx(Vote(_seats[0], 60, 61)));
                Assert.Equal(622, ValidatorSeats.Row(_seats[0].Address)!.LastSignOfLifeHeight);
                Assert.True(Finality.VotedSince(_seats[0].Address, 60));
                Assert.False(Finality.VotedSince(_seats[1].Address, 60));
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        [Fact]
        public async Task AtTheChangePointAfterAnOutage_SilentSeatsAreSuspendedForFinality_AndLeaveTheVoters()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.SeatSuspendBlocks);
            try
            {
                Globals.FinalityEnforceHeight = 600;
                Globals.SeatSuspendBlocks = 100_000;
                SeatRows(400);
                await ApplyThrough(621);
                await Apply(622, VotesTx(Vote(_seats[0], 60, 61), Vote(_seats[1], 60, 61)));
                Assert.Equal(4, Finality.VotersFor(60, 61).Count);

                ValidatorSeats.OnBlockStart(10_500); // a change point, finality stalled since epoch 60
                Assert.Equal(SeatState.Seat, ValidatorSeats.Row(_seats[0].Address)!.State);
                Assert.Equal(SeatState.Seat, ValidatorSeats.Row(_seats[1].Address)!.State);
                var silent = ValidatorSeats.Row(_seats[2].Address)!;
                Assert.Equal(SeatState.Suspended, silent.State);
                Assert.True(silent.SuspendedForFinality);
                Assert.Equal(new[] { _seats[0].Address, _seats[1].Address }.OrderBy(a => a, StringComparer.Ordinal), Finality.VotersFor(60, 61).OrderBy(a => a, StringComparer.Ordinal));
                Assert.Equal(2, Finality.Need(Finality.VotersFor(60, 61).Count));
            }
            finally { (Globals.FinalityEnforceHeight, Globals.SeatSuspendBlocks) = prior; }
        }

        /// <summary>
        /// A seat suspended for plain silence, or one that has left, is not a voter either: a stale heartbeat or an exit
        /// served at the same change point must not keep finality stuck.
        /// </summary>
        [Fact]
        public void SeatsSuspendedForSilence_OrOutOfP_AreNotVoters()
        {
            SeatRows(400);
            var rows = DbContext.DB_BtcAttest.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection);
            var silent = rows.FindById(_seats[2].Address)!;
            silent.State = SeatState.Suspended;
            silent.SuspendedForFinality = false;
            rows.Upsert(silent);
            var gone = rows.FindById(_seats[3].Address)!;
            gone.State = SeatState.Out;
            rows.Upsert(gone);
            DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Upsert(new FinalityCheckpointRow { Epoch = 60, Hash = Hex(600), Justified = true, Final = true });
            var prior = Globals.FinalityEnforceHeight;
            try
            {
                // While finality is only recorded, the voters are the set as it was.
                Globals.FinalityEnforceHeight = long.MaxValue;
                Assert.Equal(4, Finality.VotersFor(60, 61).Count);
                Globals.FinalityEnforceHeight = 600;
                Assert.Equal(new[] { _seats[0].Address, _seats[1].Address }.OrderBy(a => a, StringComparer.Ordinal), Finality.VotersFor(60, 61).OrderBy(a => a, StringComparer.Ordinal));
                // Judged by the height being judged, not the source's: a source from before the gate, an outage that began
                // then, still recovers once blocks are judged past the gate; blocks judged before it keep the old set.
                Globals.FinalityEnforceHeight = 700;
                Assert.Equal(4, Finality.VotersFor(60, 61, null, 699).Count);
                Assert.Equal(2, Finality.VotersFor(60, 61, null, 700).Count);
            }
            finally { Globals.FinalityEnforceHeight = prior; }
        }

        [Fact]
        public async Task BelowTheEnforceGate_NoOutageIsCounted_AndAVoteIsNoSignOfLife()
        {
            SeatRows(400);
            await ApplyThrough(621);
            await Apply(622, VotesTx(Vote(_seats[0], 60, 61)));
            Assert.Null(Finality.OutageSince(5_000));
            Assert.Equal(400, ValidatorSeats.Row(_seats[0].Address)!.LastSignOfLifeHeight);
        }
    }
}
