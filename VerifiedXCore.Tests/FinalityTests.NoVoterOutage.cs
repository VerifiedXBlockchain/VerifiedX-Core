using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.TrustModelRepairHeight a finality outage suspends the seats that have not voted only while some seat's
    /// vote is counted: the rule lets the seats still voting finalize. An outage nobody can vote in (no voters, every vote
    /// kept out) no longer suspends every seat at once and empties P. Below the height it does, as before.
    /// </summary>
    public partial class FinalityTests
    {
        private async Task OutageWithNoVote()
        {
            Globals.FinalityEnforceHeight = 600;
            Globals.SeatSuspendBlocks = 100_000;
            SeatRows(400);
            await ApplyThrough(621);
            Assert.Equal(60L, Finality.OutageSince(10_500));
            Assert.False(Finality.SomeVoteCountedSince(60));
        }

        [Fact]
        public async Task FromTheRepairHeight_AnOutageNobodyVotesIn_SuspendsNoSeat()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight);
            try
            {
                Globals.TrustModelRepairHeight = 10_500; // the change point itself is the first the repair judges
                await OutageWithNoVote();

                ValidatorSeats.OnBlockStart(10_500);
                Assert.All(_seats, s => Assert.Equal(SeatState.Seat, ValidatorSeats.Row(s.Address)!.State));
                Assert.Equal(_seats.Count, ValidatorSeats.SetAt(10_500)!.Members.Count);
                Assert.Equal(_seats.Count, Finality.VotersFor(60, 61).Count);
            }
            finally { (Globals.FinalityEnforceHeight, Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight) = prior; }
        }

        [Fact]
        public async Task FromTheRepairHeight_OnceOneVoteCounts_TheSeatsThatDidNotVoteAreSuspended()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight);
            try
            {
                Globals.TrustModelRepairHeight = 0;
                await OutageWithNoVote();
                await Apply(622, VotesTx(Vote(_seats[0], 60, 61)));
                Assert.True(Finality.SomeVoteCountedSince(60));

                ValidatorSeats.OnBlockStart(10_500);
                Assert.Equal(SeatState.Seat, ValidatorSeats.Row(_seats[0].Address)!.State);
                Assert.All(_seats.Skip(1), s =>
                {
                    var row = ValidatorSeats.Row(s.Address)!;
                    Assert.Equal(SeatState.Suspended, row.State);
                    Assert.True(row.SuspendedForFinality);
                });
            }
            finally { (Globals.FinalityEnforceHeight, Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight) = prior; }
        }

        [Fact]
        public async Task BelowTheRepairHeight_AnOutageNobodyVotesIn_SuspendsEverySeat()
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight);
            try
            {
                Globals.TrustModelRepairHeight = 10_501;
                await OutageWithNoVote();

                ValidatorSeats.OnBlockStart(10_500);
                Assert.All(_seats, s => Assert.True(ValidatorSeats.Row(s.Address)!.SuspendedForFinality));
                Assert.Empty(ValidatorSeats.SetAt(10_500)!.Members);
            }
            finally { (Globals.FinalityEnforceHeight, Globals.SeatSuspendBlocks, Globals.TrustModelRepairHeight) = prior; }
        }
    }
}
