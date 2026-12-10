using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A bounded exhaustive check of finality's counting rules (trust model item 10, model pass M1), driven through the
    /// real Finality.Apply on two in-memory states, one per branch of a fork after checkpoint 60 (epoch 60 is final by
    /// definition). Four seats, three needed. Honest seats follow the protocol: each stays on one branch and votes each target once from the
    /// newest source it holds justified (so 62 from 61, or from 60 when 61 was not justified when it voted). One byzantine seat casts any subset of the six links both branches have. In
    /// every one of the 10,560 cases no two different checkpoints at one epoch are final, and honest votes never conflict;
    /// with every seat honest on one branch, checkpoints keep being finalized. A vote is applied only when it could be
    /// carried (its source justified on that branch, the voter's first for that target), as block validation demands.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FinalityModelTests : IDisposable
    {
        private const int Seats = 4;
        private readonly (long, long, long, long) _prior = (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks);
        private static readonly string[] Voters = Enumerable.Range(0, Seats).Select(i => $"xModelSeat{i}").ToArray();

        public FinalityModelTests()
        {
            Globals.FinalityVoteHeight = 600;
            Globals.FinalityEpochBlocks = 10;
            Globals.SeatPopulationHeight = 500;
            Globals.SeatChangePointBlocks = 10_000;
        }

        public void Dispose() => (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks) = _prior;

        private static string H(string label) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(label))).ToLowerInvariant();

        /// <summary>A checkpoint's hash on a branch: 60 is shared, 61 and 62 differ between the branches.</summary>
        private static string Hash(char branch, long epoch) => epoch == 60 ? H("e60") : H($"{branch}{epoch}");

        private sealed record Link(char Branch, long Source, long Target);

        private static readonly Link[] AllLinks =
        {
            new('A', 60, 61), new('A', 60, 62), new('A', 61, 62),
            new('B', 60, 61), new('B', 60, 62), new('B', 61, 62),
        };

        private static FinalityVote VoteOf(string voter, Link l) => new()
        {
            ChainId = "model:chain:0", SourceEpoch = l.Source, SourceHash = Hash(l.Branch, l.Source), TargetEpoch = l.Target,
            TargetHash = Hash(l.Branch, l.Target), TargetCommitment = H($"state{l.Branch}{l.Target}"), Voter = voter,
        };

        private static LiteDatabase NewBranch(char branch)
        {
            var db = new LiteDatabase(":memory:");
            db.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow { ChangePointHeight = 500, Members = Voters.OrderBy(a => a, StringComparer.Ordinal).ToList() });
            foreach (var v in Voters)
                db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = v, BondedAtHeight = 1, FundedSinceHeight = 1 });
            db.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Upsert(new FinalityCheckpointRow { Epoch = 60, Hash = Hash(branch, 60), Justified = true, Final = true, JustifiedBySource = 60 });
            foreach (var e in new long[] { 61, 62 })
                db.GetCollection<CheckpointCommitmentRow>(CheckpointCommitment.Collection).Upsert(new CheckpointCommitmentRow { Height = e * 10, Commitment = H($"state{branch}{e}") });
            return db;
        }

        /// <summary>Applies the votes cast on one branch in target order, each only if it could be carried then.</summary>
        private static LiteDatabase Run(char branch, IEnumerable<(string Voter, Link Link)> cast)
        {
            var db = NewBranch(branch);
            var height = 700L;
            foreach (var target in new long[] { 61, 62 })
                foreach (var (voter, link) in cast.Where(c => c.Link.Branch == branch && c.Link.Target == target).OrderBy(c => c.Link.Source).ThenBy(c => c.Voter, StringComparer.Ordinal))
                {
                    var source = Finality.Checkpoint(link.Source, db);
                    if (source == null || !source.Justified || source.Hash != Hash(branch, link.Source)) continue;
                    if (db.GetCollection<FinalityVoteRow>(Finality.VotesCollection).FindById($"{target}|{voter}") != null) continue;
                    var vote = VoteOf(voter, link);
                    var data = Finality.ToData(new[] { new FinalityVotePool.Received(vote, "sig") });
                    Finality.Apply(BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, data, 1), height++, db);
                }
            return db;
        }

        /// <summary>
        /// An honest seat's whole behaviour on one branch, as the vote loop casts it: each target once, from the newest
        /// source justified in its view when it votes, so 62 from 61 when 61 was justified by then, from 60 when it was not,
        /// and 62 straight from 60 when it never voted for 61.
        /// </summary>
        private static readonly Link[][] HonestPatterns = new[] { 'A', 'B' }.SelectMany(b => new[]
        {
            new[] { new Link(b, 60, 61) },
            new[] { new Link(b, 60, 62) },
            new[] { new Link(b, 60, 61), new Link(b, 61, 62) },
            new[] { new Link(b, 60, 61), new Link(b, 60, 62) },
        }).Prepend(Array.Empty<Link>()).ToArray();

        private static IEnumerable<(string, Link)> HonestVotes(string voter, Link[] pattern) => pattern.Select(l => (voter, l));

        [Fact]
        public void NoTwoConflictingCheckpointsAreFinal_WithOneByzantineSeatOfFour_InEveryCase()
        {
            var honest = Voters.Take(3).ToArray();
            var byzantine = Voters[3];
            var n = HonestPatterns.Length;
            var cases = 0;
            // The honest seats are alike, so each combination of their patterns is taken once (in any order it counts alike).
            for (var i0 = 0; i0 < n; i0++)
            for (var i1 = i0; i1 < n; i1++)
            for (var i2 = i1; i2 < n; i2++)
            for (var mask = 0; mask < 1 << AllLinks.Length; mask++)
            {
                var (c0, c1, c2) = (HonestPatterns[i0], HonestPatterns[i1], HonestPatterns[i2]);
                var cast = HonestVotes(honest[0], c0).Concat(HonestVotes(honest[1], c1)).Concat(HonestVotes(honest[2], c2))
                    .Concat(AllLinks.Where((_, i) => (mask & (1 << i)) != 0).Select(l => (byzantine, l))).ToList();

                // Honest votes never conflict with each other.
                var honestVotes = cast.Where(x => x.Item1 != byzantine).Select(x => VoteOf(x.Item1, x.Item2)).ToList();
                Assert.DoesNotContain(honestVotes, a => honestVotes.Any(b => FinalityVote.Conflict(a, b)));

                using var a = Run('A', cast);
                using var b = Run('B', cast);
                var finalA = a.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Find(x => x.Final).ToDictionary(x => x.Epoch, x => x.Hash);
                var finalB = b.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).Find(x => x.Final).ToDictionary(x => x.Epoch, x => x.Hash);
                foreach (var (epoch, hash) in finalA)
                    Assert.True(!finalB.TryGetValue(epoch, out var other) || other == hash, $"conflicting finality at epoch {epoch}: honest patterns {i0},{i1},{i2}, byzantine mask {mask}");
                // A final checkpoint past the fork on one branch, and justification of the other branch past it, never both.
                if (finalA.ContainsKey(61))
                    Assert.Null(b.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).FindOne(x => x.Epoch == 62 && x.Justified));
                if (finalB.ContainsKey(61))
                    Assert.Null(a.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).FindOne(x => x.Epoch == 62 && x.Justified));
                cases++;
            }
            Assert.Equal(165 * 64, cases);
        }

        [Fact]
        public void WithEverySeatHonestOnOneBranch_CheckpointsAreFinalized()
        {
            var full = HonestPatterns[3]; // A: 60 to 61, then 61 to 62
            var cast = Voters.SelectMany(v => HonestVotes(v, full)).ToList();
            using var a = Run('A', cast);
            Assert.True(Finality.Checkpoint(61, a)!.Final);
            Assert.True(Finality.Checkpoint(62, a)!.Justified);
            // Three honest of four are enough, the fourth silent.
            using var three = Run('A', Voters.Take(3).SelectMany(v => HonestVotes(v, full)).ToList());
            Assert.True(Finality.Checkpoint(61, three)!.Final);
        }

        [Fact]
        public void TwoSeatsOfFour_CanNeverJustify_WhateverTheyCast()
        {
            for (var mask = 0; mask < 1 << AllLinks.Length; mask++)
            {
                var cast = Voters.Take(2).SelectMany(v => AllLinks.Where((_, i) => (mask & (1 << i)) != 0).Select(l => (v, l))).ToList();
                using var a = Run('A', cast);
                Assert.Null(a.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection).FindOne(x => x.Epoch > 60 && x.Justified));
            }
        }
    }
}
