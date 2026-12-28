using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A chain whose seats start at the finality gate: the first checkpoint (block 600) is also the seats' first change
    /// point, as on a network that turns the trust model's rules on at one height. The set taken at block 600 is the one
    /// the first link's voters come from.
    /// </summary>
    public partial class FinalityTests
    {
        private void SeatsStartAtTheGate()
        {
            Globals.SeatPopulationHeight = 600;
            var sets = DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection);
            sets.DeleteAll();
            // The set block 600 took at its start: the chain is applied from block 601.
            sets.Upsert(new SeatSetRow { ChangePointHeight = 600, Members = _seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList() });
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 600, Hash = Hex(600), PrevHash = Hex(599), Transactions = new List<Transaction>() });
            Globals.LastBlock = new Block { Height = 600, Hash = Hex(600) };
        }

        [Fact]
        public async Task SeatsStartingAtTheGate_AreTheVotersOfTheFirstLink_AndJustifyIt()
        {
            SeatsStartAtTheGate();
            await ApplyThrough(621);
            Assert.True(Finality.Checkpoint(60)!.Final);
            Assert.Equal(_seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), Finality.VotersFor(60, 61));

            var votes = _seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray();
            Assert.Null(Finality.Refusal(Carried(votes), 622));
            await Apply(622, VotesTx(votes));
            Assert.True(Finality.Checkpoint(61)!.Justified);
            Assert.True(Finality.VotedSince(_seats[0].Address, 60));
        }

        [Fact]
        public async Task SeatsStartingAtTheGate_MayHaveCountedOnTheFirstLink_SoTheirDoubleVotesAreEvidence()
        {
            SeatsStartAtTheGate();
            await ApplyThrough(621);
            Assert.True(SlashingEvidence.MayHaveCounted(_seats[0].Address, 60, 61, 622));
            Assert.False(SlashingEvidence.MayHaveCounted(NewSeat().Address, 60, 61, 622));
        }

        [Fact]
        public async Task SeatsStartingBeforeTheGate_KeepTheSetInForceAtIt()
        {
            // The usual layout: the set at the gate is the one taken at the change point below it, never a later one.
            await ApplyThrough(621);
            Assert.Equal(_seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal), Finality.VotersFor(60, 61));
            Assert.Equal(500, ValidatorSeats.SetForCheckpoint(600)!.ChangePointHeight);
        }
    }
}
