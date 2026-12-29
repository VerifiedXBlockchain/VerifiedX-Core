using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Finality's votes counted in chain state (trust model item 10). Four seats; checkpoints every 10 blocks from block
    /// 600, so checkpoint 600 (epoch 60) is justified and final by definition; a vote is carried 12 blocks after its target
    /// at the earliest; three of four votes justify. Blocks are applied with StateData.UpdateTreis.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class FinalityTests : IDisposable
    {
        private sealed record Seat(PrivateKey Key, string Pub, string Address);

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly (long, long, long, long, long, long) _priorHeights = (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.ValidatorBondHeight, Globals.BitcoinAttestationRecordHeight);
        private readonly List<Seat> _seats = Enumerable.Range(0, 4).Select(_ => NewSeat()).ToList();

        public FinalityTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"finality_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 0, Hash = Hex(0), Transactions = new List<Transaction>() });
            Globals.FinalityVoteHeight = 600;
            Globals.FinalityEpochBlocks = 10;
            Globals.SeatPopulationHeight = 500;
            Globals.SeatChangePointBlocks = 10_000;
            Globals.ValidatorBondHeight = long.MaxValue;
            Globals.BitcoinAttestationRecordHeight = long.MaxValue;
            Globals.LastBlock = new Block { Height = 599, Hash = Hex(599) };
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
            {
                ChangePointHeight = 500, Members = _seats.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(),
            });
            foreach (var s in _seats)
                DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = s.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
            FinalityVotePool.ResetForTests();
            FinalityVoteService.ResetForTests();
        }

        public void Dispose()
        {
            FinalityVotePool.ResetForTests();
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            (Globals.FinalityVoteHeight, Globals.FinalityEpochBlocks, Globals.SeatPopulationHeight, Globals.SeatChangePointBlocks, Globals.ValidatorBondHeight, Globals.BitcoinAttestationRecordHeight) = _priorHeights;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Seat NewSeat()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new Seat(key, pub, AccountData.GetHumanAddress(pub));
        }

        private static string Hex(long height) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("block" + height))).ToLowerInvariant();

        private static readonly long FirstStamp = VerifiedXCore.Utilities.TimeUtil.GetTime() + 86_400;
        /// <summary>The time of a block of these tests: one second a block and always a day ahead of the clock, whatever the date, as Finality.NoteFinal compares the two.</summary>
        private static long Stamp(long height) => FirstStamp + height;

        private static async Task Apply(long height, params Transaction[] txs)
        {
            var block = new Block { Height = height, Hash = Hex(height), PrevHash = Hex(height - 1), StateRoot = "root" + height, Timestamp = Stamp(height), Transactions = txs.ToList() };
            BlockchainData.GetBlocks().InsertSafe(block);
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
        }

        private static async Task ApplyThrough(long to)
        {
            for (var h = (Globals.LastBlock?.Height ?? 599) + 1; h <= to; h++) await Apply(h);
        }

        private FinalityVotePool.Received Vote(Seat s, long source, long target, string? commitment = null, string? targetHash = null)
        {
            var targetHeight = FinalityVote.HeightOf(target);
            var v = new FinalityVote
            {
                ChainId = ConsensusMessageFormatter.ChainIdAt(targetHeight), SourceEpoch = source, SourceHash = Hex(FinalityVote.HeightOf(source)),
                TargetEpoch = target, TargetHash = targetHash ?? Hex(targetHeight),
                TargetCommitment = commitment ?? CheckpointCommitment.At(targetHeight)!.Commitment, Voter = s.Address,
            };
            return new FinalityVotePool.Received(v, SignatureService.CreateSignature(v.Text, s.Key, s.Pub));
        }

        private static Transaction VotesTx(params FinalityVotePool.Received[] votes) =>
            BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(votes), 1_800_000_000L);

        private static List<Finality.Carried> Carried(params FinalityVotePool.Received[] votes) => votes.Select(v => new Finality.Carried(v.Vote, v.Signature)).ToList();

        [Fact]
        public async Task TwoThirdsOfTheSeats_JustifyACheckpoint_AndTheNextOne_FinalizesIt()
        {
            await ApplyThrough(601);
            var first = Finality.Checkpoint(60)!;
            Assert.True(first.Justified && first.Final);
            Assert.Equal(Hex(600), first.Hash);

            await ApplyThrough(621);
            var votes = _seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray();
            Assert.Null(Finality.Refusal(Carried(votes), 622));
            await Apply(622, VotesTx(votes));
            Assert.True(Finality.Checkpoint(61)!.Justified);
            Assert.Equal(61, Finality.LastJustified()!.Epoch);
            Assert.Equal(60, Finality.LastFinal()!.Epoch);
            Assert.True(Finality.IsFinal(600));
            Assert.False(Finality.IsFinal(601));

            await ApplyThrough(631);
            await Apply(632, VotesTx(_seats.Take(3).Select(s => Vote(s, 61, 62)).ToArray()));
            Assert.Equal(62, Finality.LastJustified()!.Epoch);
            Assert.Equal(61, Finality.LastFinal()!.Epoch);
            Assert.True(Finality.IsFinal(610));
            Assert.False(Finality.IsFinal(611));
        }

        [Fact]
        public async Task TwoOfFourVotes_JustifyNothing()
        {
            await ApplyThrough(621);
            await Apply(622, VotesTx(_seats.Take(2).Select(s => Vote(s, 60, 61)).ToArray()));
            Assert.Null(Finality.Checkpoint(61));
            Assert.Equal(60, Finality.LastJustified()!.Epoch);
        }

        [Fact]
        public async Task AVoteIsCarried_OnlyWhenItCouldCount()
        {
            await ApplyThrough(621);
            var stranger = NewSeat();
            var ok = Vote(_seats[0], 60, 61);
            Assert.Null(Finality.Refusal(Carried(ok), 622));
            Assert.Contains("too near", Finality.Refusal(Carried(ok), 621));
            Assert.Contains("not a voter", Finality.Refusal(Carried(Vote(stranger, 60, 61)), 622));
            Assert.Contains("source", Finality.Refusal(Carried(Vote(_seats[0], 59, 61)), 622));
            Assert.Contains("this chain's checkpoint", Finality.Refusal(Carried(Vote(_seats[0], 60, 61, targetHash: Hex(9999))), 622));
            Assert.Contains("two votes", Finality.Refusal(Carried(ok, Vote(_seats[0], 60, 61, commitment: new string('e', 64))), 622));
            Assert.Contains("signature", Finality.Refusal(new List<Finality.Carried> { new(ok.Vote, Vote(_seats[1], 60, 61).Signature) }, 622));
            Assert.Contains("not taken", Finality.Refusal(Carried(ok), 599));

            await Apply(622, VotesTx(ok));
            Assert.Contains("already carried", Finality.Refusal(Carried(ok), 623));
            Assert.Null(Finality.Parse("{\"Votes\":[]}", 623));
            Assert.Null(Finality.Parse("{\"Votes\":[{\"Text\":\"x\",\"Signature\":\"y\"}]}", 623));
        }

        /// <summary>Anything counted can be slashed: a seat whose bond was released by the target does not count.</summary>
        [Fact]
        public async Task AVoterWhoseBondIsReleasedAtTheTarget_IsNotCounted()
        {
            var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
            bonds.Upsert(new ValidatorBondRow { Address = _seats[3].Address, BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = 400, Released = true });
            await ApplyThrough(621);
            Assert.Contains("bond held", Finality.Refusal(Carried(Vote(_seats[3], 60, 61)), 622));
            // The bar stays three of four: the other three still justify.
            await Apply(622, VotesTx(_seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray()));
            Assert.True(Finality.Checkpoint(61)!.Justified);
        }

        [Fact]
        public async Task AVoteForAnotherState_IsKeptNotCounted_AndTwoThirdsForAnotherStateStopTheNode()
        {
            await ApplyThrough(621);
            var other = new string('e', 64);
            await Apply(622, VotesTx(Vote(_seats[0], 60, 61, commitment: other), Vote(_seats[1], 60, 61, commitment: other), Vote(_seats[2], 60, 61)));
            Assert.Null(Finality.Checkpoint(61)); // one counts here, two are kept for another state: below the bar either way
            Assert.Equal(2, DbContext.DB_BtcAttest.GetCollection<FinalityVoteRow>(Finality.VotesCollection).Count(x => !x.Counted));
            // A third seat for that other state: two thirds committed to a state this node does not have. It stops for good:
            // its signing record is marked, so it signs nothing slashable from that state until its state is repaired.
            SigningRecord.UseMemoryForTests(true);
            SigningRecord.ResetForTests();
            try
            {
                Assert.Throws<NodeStateFaultException>(() => Finality.Apply(VotesTx(Vote(_seats[3], 60, 61, commitment: other)), 623));
                Assert.True(SigningRecord.SilencedThrough() > 1_000_000_000L);
                Assert.Contains("two thirds of the seats committed", SigningRecord.Refusal(700));
            }
            finally { SigningRecord.UseMemoryForTests(false); }
        }

        [Fact]
        public void ABlock_CarriesAVotersVoteForACheckpointOnce()
        {
            var state = new BtcAttestBlockRules.State();
            var a = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, "{\"Votes\":[{\"Text\":\"" + "VFX_FINALITY_V1|mainnet:abc:0|60|" + Hex(600) + "|61|" + Hex(610) + "|" + Hex(1) + "|xV1" + "\",\"Signature\":\"s\"}]}", 1);
            Globals.LastBlock = new Block { Height = 630 };
            Assert.True(BtcAttestBlockRules.TryRegister(a, state).Ok);
            var b = BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, a.Data, 2);
            Assert.False(BtcAttestBlockRules.TryRegister(b, state).Ok);
        }

        [Fact]
        public async Task ASeat_VotesForTheNewestCheckpointWithTheDelayOnIt_FromItsJustifiedSource_Once()
        {
            var priorKey = FinalityVoteService.LocalKey;
            var priorPost = FinalityVoteService.Post;
            var priorSynced = Globals.IsChainSynced;
            var posted = new List<string>();
            try
            {
                FinalityVoteRecord.UseMemoryForTests(true);
                SigningRecord.UseMemoryForTests(true);
                SigningRecord.ResetForTests();
                Globals.IsChainSynced = true;
                FinalityVoteService.LocalKey = () => (_seats[0].Address, _seats[0].Key, _seats[0].Pub);
                FinalityVoteService.Post = (ip, json) => { posted.Add(ip); return Task.FromResult<string?>("held"); };
                await ApplyThrough(621);
                Assert.Equal("no checkpoint to vote for yet", await FinalityVoteService.VoteOnceAsync()); // 610 has 11 blocks on it
                await Apply(622);
                var text = await FinalityVoteService.VoteOnceAsync();
                Assert.True(FinalityVote.TryParse(text, out var v, out _), text);
                Assert.Equal((60L, 61L, _seats[0].Address), (v!.SourceEpoch, v.TargetEpoch, v.Voter));
                Assert.Equal(CheckpointCommitment.At(610)!.Commitment, v.TargetCommitment);
                Assert.Single(FinalityVotePool.ForTarget(61));
                Assert.Equal("voted already, sent recently", await FinalityVoteService.VoteOnceAsync());

                // A send that failed is made again, the same vote, once the wait between sends has passed.
                FinalityVoteService.ResetForTests();
                FinalityVotePool.ResetForTests();
                var resent = await FinalityVoteService.VoteOnceAsync();
                Assert.Equal("resent: " + text, resent);
                Assert.Single(FinalityVotePool.ForTarget(61));

                // Once a block carries it, it is not sent again.
                await Apply(623, VotesTx(FinalityVotePool.ForTarget(61).Single()));
                FinalityVoteService.ResetForTests();
                Assert.Equal("voted already, and carried", await FinalityVoteService.VoteOnceAsync());
            }
            finally
            {
                FinalityVoteService.LocalKey = priorKey;
                FinalityVoteService.Post = priorPost;
                Globals.IsChainSynced = priorSynced;
                FinalityVoteRecord.UseMemoryForTests(false);
                SigningRecord.UseMemoryForTests(false);
            }
        }
    
        /// <summary>Mainnet-sized votes are split into transactions a block accepts, by size as well as count.</summary>
        [Fact]
        public void Votes_AreSplitByCharactersAsWellAsCount()
        {
            var realSignature = SignatureService.CreateSignature("a vote", _seats[0].Key, _seats[0].Pub);
            var votes = Enumerable.Range(0, 64).Select(i =>
            {
                var v = new FinalityVote
                {
                    ChainId = "mainnet:" + new string('a', 64) + ":0", SourceEpoch = 152_300, SourceHash = Hex(1), TargetEpoch = 152_301,
                    TargetHash = Hex(2), TargetCommitment = Hex(3), Voter = "R" + i.ToString("D33"),
                };
                return new FinalityVotePool.Received(v, realSignature);
            }).ToList();
            Assert.True(Finality.ToData(votes).Length > Globals.FinalityTxMaxChars);
            var chunks = Finality.Chunks(votes);
            Assert.True(chunks.Count >= 2);
            Assert.All(chunks, c => Assert.True(c.Count <= Globals.FinalityVotesPerTx && Finality.ToData(c).Length <= Globals.FinalityTxMaxChars));
            Assert.Equal(64, chunks.Sum(c => c.Count));
        }

        /// <summary>A seat that is not one of the link's voters (counting's own test) does not vote.</summary>
        [Fact]
        public async Task ASeatOutsideTheLinksVoters_DoesNotVote()
        {
            var priorKey = FinalityVoteService.LocalKey;
            var priorSynced = Globals.IsChainSynced;
            try
            {
                var stranger = NewSeat();
                Globals.IsChainSynced = true;
                FinalityVoteService.LocalKey = () => (stranger.Address, stranger.Key, stranger.Pub);
                await ApplyThrough(622);
                Assert.Equal("not a voter of this link", await FinalityVoteService.VoteOnceAsync());
            }
            finally { FinalityVoteService.LocalKey = priorKey; Globals.IsChainSynced = priorSynced; }
        }

        /// <summary>A vote already waiting in the mempool does not hold back the others: they are gathered without it.</summary>
        [Fact]
        public async Task AVotePendingInTheMempool_DoesNotHoldBackNewOnes()
        {
            var priorSubmit = FinalityVoteService.Submit;
            var priorCaster = Globals.IsBlockCaster;
            var priorCasters = Globals.BlockCasters;
            var submitted = new List<Transaction>();
            try
            {
                Globals.BlockCasters = new System.Collections.Concurrent.ConcurrentBag<Peers>();   // no turns: this caster gathers at once
                await ApplyThrough(622);
                var votes = _seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray();
                foreach (var v in votes) Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature));
                TransactionData.GetPool().InsertSafe(VotesTx(votes[0]));
                Globals.IsBlockCaster = true;
                FinalityVoteService.Submit = tx => { submitted.Add(tx); return Task.FromResult((true, "")); };
                Assert.Equal(1, await FinalityVoteService.GatherOnceAsync());
                var carried = Finality.Parse(submitted.Single().Data, 623)!;
                Assert.Equal(new[] { _seats[1].Address, _seats[2].Address }.OrderBy(a => a, StringComparer.Ordinal), carried.Select(c => c.Vote.Voter).OrderBy(a => a, StringComparer.Ordinal));
            }
            finally { FinalityVoteService.Submit = priorSubmit; Globals.IsBlockCaster = priorCaster; Globals.BlockCasters = priorCasters; }
        }
    }
}
