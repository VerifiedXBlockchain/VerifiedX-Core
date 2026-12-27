using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Two branches of a chain on which finality stands still: on one the voters of the last final checkpoint vote, on the other the seats in
    /// force (Globals.FinalityVotersRenewedHeight). The two lists may have no seat in common. In memory: state and votes only.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FinalityVoterListsTests : IDisposable
    {
        private static readonly List<string> Seats = Enumerable.Range(0, 12).Select(i => $"xSeat{(char)('a' + i)}").ToList();
        private readonly long[] _prior = { Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight, Globals.FinalityLeastVotesHeight, Globals.FinalityVotersRenewedHeight,
            Globals.FinalityEpochBlocks, Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.SeatSuspendedExitBlocks };

        public void Dispose() => Set(_prior);

        private static void Set(long[] v) => (Globals.FinalityVoteHeight, Globals.FinalityEnforceHeight, Globals.FinalityLeastVotesHeight, Globals.FinalityVotersRenewedHeight,
            Globals.FinalityEpochBlocks, Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.SeatSuspendedExitBlocks) = (v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7]);

        private static string Hex(string label) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(label))).ToLowerInvariant();

        /// <summary>A branch at whose last final checkpoint, epoch 60, the first four seats were in P. All twelve are at every change point since.</summary>
        private static LiteDatabase Branch(string name)
        {
            var db = new LiteDatabase(":memory:");
            for (var at = 590L; at < 1_000; at += Globals.SeatChangePointBlocks)
                db.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow { ChangePointHeight = at, Members = Seats.Take(at == 590 ? 4 : 12).ToList(), Reference = 12 });
            foreach (var seat in Seats)
            {
                db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = seat, BondedAtHeight = 1, FundedSinceHeight = 1 });
                db.GetCollection<ValidatorSeatRow>(ValidatorSeats.Collection).Upsert(new ValidatorSeatRow { Address = seat, State = SeatState.Seat });
            }
            db.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Upsert(new FinalityCheckpointRow { Epoch = 60, Hash = Hex("60"), Justified = true, Final = true, JustifiedBySource = 60 });
            for (var epoch = 61L; epoch < 100; epoch++)
                db.GetCollection<CheckpointCommitmentRow>(CheckpointCommitment.Collection).Upsert(new CheckpointCommitmentRow { Height = epoch * 10, Commitment = Hex(name + "state" + epoch) });
            return db;
        }

        /// <summary>Every one of them votes for a checkpoint of the branch from its newest justified one. Gives the newest final epoch after that.</summary>
        private static long Vote(LiteDatabase db, string name, long target, IEnumerable<string> voters)
        {
            var source = Finality.LastJustified(db)!;
            var votes = voters.Select(v => new FinalityVotePool.Received(new FinalityVote
            {
                ChainId = "model:chain:0", SourceEpoch = source.Epoch, SourceHash = source.Hash, TargetEpoch = target, TargetHash = Hex(name + target), TargetCommitment = Hex(name + "state" + target), Voter = v,
            }, "sig")).ToList();
            Finality.Apply(BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(votes), 1), target * 10 + 13, db);
            return Finality.LastFinal(db)!.Epoch;
        }

        /// <summary>
        /// The four voters of the last final checkpoint make the last one under their list final on one branch. On the other the eight others vote
        /// for every checkpoint from the first under the list of the seats in force: that decides nothing for a whole change point
        /// interval, counted from the height where the rule starts if finality stood still for longer already.
        /// </summary>
        [Theory]
        [InlineData(1, 80)]
        [InlineData(850, 85)]
        public void TheOldVotersAndTheNew_DoNotEachMakeACheckpointFinal_WithinAChangePointInterval(long height, long first)
        {
            Set(new long[] { 1, 1, 1, height, 10, 500, 90, 200 });
            var (old, others) = (Seats.Take(4), Seats.Skip(4));
            using (var a = Branch("a"))
            {
                Vote(a, "a", first - 2, old);
                Assert.Equal(first - 2, Vote(a, "a", first - 1, old));
            }
            using var b = Branch("b");
            for (var epoch = first - 2; epoch < first + 9; epoch++)
                Assert.Equal(60, Vote(b, "b", epoch, others));
            Assert.Equal(60, Finality.LastJustified(b)!.Epoch);
            Vote(b, "b", first + 9, others);
            Assert.Equal(first + 9, Finality.LastJustified(b)!.Epoch);
            Assert.Equal(first + 9, Vote(b, "b", first + 10, others));
        }
    }
}
