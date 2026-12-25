using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using SignatureService = VerifiedXCore.Services.SignatureService;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A committee that lets checkpoints be justified and none become final. Ten seats, seven votes needed; the first five are
    /// the committee. Asked where a validator answers it: whether the committee's probe is acknowledged
    /// (VreeService.AnswerProbeAsync) and whether an elector signs an election at a stalled tip (VreeService.AnswerSignature).
    /// </summary>
    public partial class SeatRollCallTests
    {
        public enum Carrying
        {
            /// <summary>The votes for every second checkpoint, in time, and none for the others.</summary>
            EveryOther,
            /// <summary>As that, and for the others one vote fewer than needed.</summary>
            EveryOtherAndOneShort,
            /// <summary>Of three checkpoints: none for the first, those for the second once voting for the third has begun, those for the third in time.</summary>
            SomeLate,
            /// <summary>For every checkpoint all votes needed but one in time, and the last once voting for the next has begun: each is justified, from the last but one.</summary>
            LastVoteLate,
        }

        /// <summary>The votes a committee carries of those cast for a checkpoint at a tip, each with the block that carries it.</summary>
        private delegate IEnumerable<(FinalityVotePool.Received Vote, long At)> Plan(long target, List<FinalityVotePool.Received> votes, long tip);

        /// <summary>Every vote two blocks after it was cast.</summary>
        private static readonly Plan Honest = (_, votes, tip) => votes.Select(v => (v, tip + 2));

        private static Plan Dishonest(Carrying how) => (target, votes, _) =>
        {
            var inTime = Opens(target) + 2;
            var late = Opens(target + 1) + 1;                                                     // voting for the next one began at the block before
            return how switch
            {
                Carrying.EveryOther => target % 2 == 0 ? votes.Select(v => (v, inTime)) : votes.Take(0).Select(v => (v, 0L)),
                Carrying.EveryOtherAndOneShort => votes.Take(target % 2 == 0 ? votes.Count : 6).Select(v => (v, inTime)),
                Carrying.SomeLate => (target % 3) switch { 0 => votes.Select(v => (v, inTime)), 1 => votes.Take(0).Select(v => (v, 0L)), _ => votes.Select(v => (v, late)) },
                _ => votes.Take(7).Select((v, i) => (v, i < 6 ? inTime : late)),
            };
        };

        /// <summary>A membership record that puts these seats in office from a block on.</summary>
        private static void PutInOffice(IEnumerable<Seat> members, long seq, long from, string changeType)
        {
            var record = new CasterMembershipRecord
            {
                RecordSeq = seq, EffectiveFromHeight = from, PrevRecordHash = "prev" + seq, ChangeType = changeType,
                Casters = members.Select(s => new CasterInfo { Address = s.Address, PeerIP = "8.8.8.8", PublicKey = s.Pub }).OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
            };
            record.RecordHash = CasterMembershipStore.ComputeRecordHash(record);
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(record.RecordSeq, record);
            CasterMembershipStore.InvalidateCache();
        }

        private List<Seat> Office => _seats.Take(5).ToList();

        /// <summary>
        /// The network of ten with its committee in office, seen by the node of the seat after them. The first checkpoints are
        /// carried as they should be: 61 is final.
        /// </summary>
        private async Task NetworkWithCommittee()
        {
            await Network(10, Start);
            (Globals.VreeActivationHeight, Globals.VrfSeedHeight, Globals.CertEnforceHeight) = (1, Start + Globals.VrfAnchorLagBlocks, 1); // an election's seed is block Start's
            CasterMembershipStore.InvalidateCache();
            VreeService.ResetForTests();
            PutInOffice(Office, 0, Start, "Genesis");
            var me = _seats[5];
            Globals.ValidatorAddress = me.Address;
            VreeService.LocalKey = () => (me.Address, me.Key, me.Pub);
            VreeService.HttpGet = (_, _) => Task.FromResult<string?>(null);
            await RunCommittee(Opens(62) + 3, _ => _seats, Honest);
            Assert.Equal(61, Finality.LastFinal()!.Epoch);
        }

        /// <summary>
        /// Runs the chain through <paramref name="until"/>. Each seat of <paramref name="voting"/> votes for a checkpoint from the newest
        /// justified one, as voting opens or <paramref name="delay"/> blocks later, and this node hears it; the blocks carry what
        /// <paramref name="plan"/> says. This node takes a turn of its vote loop at every block; <paramref name="atTip"/> is asked after each.
        /// </summary>
        private static async Task RunCommittee(long until, Func<long, IEnumerable<Seat>> voting, Plan plan, Action<long>? atTip = null, Func<Seat, long>? delay = null)
        {
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            for (var h = Globals.LastBlock.Height + 1; h <= until; h++)
            {
                await FinalityVoteService.StepAsync();
                var target = FinalityVoteService.TargetEpochAt(h - 1);
                if (target > Finality.FirstEpoch)
                {
                    var source = Finality.LastJustified()!.Epoch;
                    var votes = voting(target).Where(s => h - 1 == Opens(target) + (delay?.Invoke(s) ?? 0)).Select(s => Vote(s, source, target)).ToList();
                    foreach (var v in votes) Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature));
                    if (votes.Count > 0) due.AddRange(plan(target, votes, h - 1));
                }
                var now = due.Where(d => d.At == h).Select(d => d.Vote).ToList();
                await Apply(h, now.Count > 0 ? new[] { VotesTx(now, h) } : Array.Empty<Transaction>());
                atTip?.Invoke(h);
            }
            await FinalityVoteService.StepAsync();
        }

        /// <summary>The answer of this validator to a committee member's probe with the tip, certified by three of the committee.</summary>
        private static async Task<VreeProbeAnswer> Probe(List<Seat> committee)
        {
            var tip = Globals.LastBlock;
            var message = ConsensusMessageFormatter.FormatAttestationV1(tip.Height, tip.Hash, committee[0].Address, tip.PrevHash);
            return await VreeService.AnswerProbeAsync(new VreeProbe
            {
                Height = tip.Height, Hash = tip.Hash, PrevHash = tip.PrevHash, Validator = committee[0].Address, Version = 4, Prober = committee[0].Address,
                Certificate = new ConsensusCertificate
                {
                    BlockHeight = tip.Height, BlockHash = tip.Hash, WinnerAddress = committee[0].Address, PrevHash = tip.PrevHash,
                    Attestations = committee.Take(3).Select(s => new CasterAttestation { CasterAddress = s.Address, Signature = SignatureService.CreateSignature(message, s.Key, s.Pub) }).ToList(),
                },
            }, null);
        }

        /// <summary>This validator's answer for rung 0 when the tip has stood for seven minutes and the committee still answers.</summary>
        private static VreeSignatureAnswer Elect()
        {
            Globals.LastBlock.Timestamp = Globals.LastBlockAddedTimestamp = TimeUtil.GetTime() - 420;
            VreeElection.ClearCachesForTests();
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: false);
            return VreeService.AnswerSignature(Globals.LastBlock.Height, 0);
        }

        private static void NotBlamed(long tip) => Assert.Null(Finality.CommitteeCensorsVotes(tip));

        /// <summary>
        /// The committee justifies checkpoint after checkpoint and lets none become final. Within twelve checkpoints a validator that
        /// heard the votes acknowledges it no more, and signs the election of another though it answers.
        /// </summary>
        [Theory]
        [InlineData(Carrying.EveryOther)]
        [InlineData(Carrying.EveryOtherAndOneShort)]
        [InlineData(Carrying.SomeLate)]
        [InlineData(Carrying.LastVoteLate)]
        public async Task ACommitteeThatJustifiesCheckpoints_AndLetsNoneBecomeFinal_IsReplaced(Carrying how)
        {
            await NetworkWithCommittee();
            var before = await Probe(Office);
            Assert.True(before.Ack, before.Reason);

            await RunCommittee(Opens(75), _ => _seats, Dishonest(how));
            var (final, justified) = (Finality.LastFinal()!.Epoch, Finality.LastJustified()!.Epoch);
            Assert.True(final <= 62 && justified >= 72, $"final {final}, justified {justified}");

            var answer = await Probe(Office);
            Assert.False(answer.Ack);
            Assert.StartsWith("finality:", answer.Reason);
            var signed = Elect();
            Assert.True(signed.Signature.Length > 0, signed.Refusal);

            // A node that was not there to hear the votes blames nobody.
            SeatRollCallService.ResetForTests();
            NotBlamed(Globals.LastBlock.Height);
        }

        /// <summary>
        /// An honest committee carries every vote it gets. Four of ten seats are away, then back. At no block does a validator hold a
        /// proof against it: not in the outage, not as the votes return at once, and not when theirs come so late for a time that
        /// each checkpoint is justified after voting for the next began, and that one's voters are split over two sources.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(9)]
        public async Task AnHonestCommittee_IsNotReplaced_AfterAnOutage(long lateBy)
        {
            await NetworkWithCommittee();
            var away = _seats.Skip(6).Select(s => s.Address).ToHashSet();
            await RunCommittee(Opens(80), _ => _seats.Take(6), Honest, NotBlamed);
            Assert.Equal((61, 62), (Finality.LastFinal()!.Epoch, Finality.LastJustified()!.Epoch));

            await RunCommittee(Opens(95), _ => _seats, Honest, NotBlamed, s => away.Contains(s.Address) ? lateBy : 0);
            await RunCommittee(Opens(98), _ => _seats, Honest, NotBlamed);
            Assert.True(Finality.LastFinal()!.Epoch >= 96);
            Assert.True((await Probe(Office)).Ack);
        }

        /// <summary>
        /// The outage lasts until the change point suspends the four seats. Fewer votes are needed from then on, no more than blocks
        /// had carried for every checkpoint of the outage: the committee that carried them held nothing back.
        /// </summary>
        [Fact]
        public async Task AnHonestCommittee_IsNotReplaced_WhenTheChangePointSuspendsTheAbsent()
        {
            await NetworkWithCommittee();
            var here = _seats.Take(6).ToList();
            await RunTerm(here, _seats.Skip(6).ToList(), Voting.Stopped, 63, 1_200);
            NotBlamed(1_199);
            Globals.ValidatorAddress = here[5].Address;
            await RunCommittee(1_200, _ => here, Honest, NotBlamed);
            Assert.Equal(6, Seated(_seats));
            Assert.Equal(4, Finality.Need(Finality.VotersFor(62).Count));

            await RunCommittee(Opens(123), _ => here, Honest, NotBlamed);
            Assert.True(Finality.LastFinal()!.Epoch >= 121);
        }

        /// <summary>
        /// One seat is away and three show their votes to every seat but the committee's. It gets them only where the seats pass them
        /// on, from when finality is behind, and carries them then: no block gives a proof against it.
        /// </summary>
        [Fact]
        public async Task VotesTheCommitteeWasNotSent_AreNoProofAgainstIt()
        {
            await NetworkWithCommittee();
            var hiding = _seats.Skip(6).Take(3).Select(s => s.Address).ToHashSet();
            var passedOn = 0;
            await RunCommittee(Opens(95), _ => _seats.Take(9), (target, votes, tip) => votes.SelectMany(v =>
            {
                if (!hiding.Contains(v.Vote.Voter)) return new[] { (v, tip + 2) };
                var relayed = SeatRollCallService.HeardInTimeThrough(target) + 1;
                if (FinalityVote.EpochOf(relayed) - Finality.LastFinal()!.Epoch < SeatRollCallService.StalledEpochs) return Array.Empty<(FinalityVotePool.Received, long)>();
                passedOn++;
                return new[] { (v, relayed + 2) };
            }), NotBlamed);
            Assert.True(passedOn > 0);
            Assert.True(Finality.LastFinal()!.Epoch >= 90);
        }

        private static FinalityVotePool.Received NoBlockTakes(FinalityVotePool.Received vote, Seat s, char other)
        {
            var v = vote.Vote;
            var junk = new FinalityVote { ChainId = v.ChainId, SourceEpoch = v.SourceEpoch, SourceHash = v.SourceHash, TargetEpoch = v.TargetEpoch, Voter = v.Voter, TargetHash = new string(other, 64), TargetCommitment = new string('e', 64) };
            return new FinalityVotePool.Received(junk, SignatureService.CreateSignature(junk.Text, s.Key, s.Pub));
        }

        /// <summary>A caster is sent a voter's vote for a block that is not this chain's, then the one blocks take: it carries that one.</summary>
        [Fact]
        public async Task AVoteNoBlockTakes_SentFirst_DoesNotKeepTheOtherOut()
        {
            await NetworkWithCommittee();
            await RunCommittee(Opens(63), _ => _seats.Take(0), Honest);
            var good = Vote(_seats[9], 62, 63);
            foreach (var v in new[] { NoBlockTakes(good, _seats[9], 'd'), good }) Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature));
            var carried = Assert.Single(Finality.Includable(Globals.LastBlock.Height + 1));
            Assert.Equal(good.Vote.Text, carried.Vote.Text);
            await Apply(Globals.LastBlock.Height + 1, VotesTx(new List<FinalityVotePool.Received> { carried }, Globals.LastBlock.Height + 1));
            Assert.True(Finality.VoteCarried(63, _seats[9].Address));
        }

        /// <summary>
        /// Three voters sign two votes for each checkpoint: the one this node hears, and another that blocks carry instead of it, or
        /// that leaves the committee without the first while this node knows both. Neither is a proof against the committee.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task VotersThatSignTwoVotes_AreNoProofAgainstTheCommittee(bool carried)
        {
            await NetworkWithCommittee();
            var twice = _seats.Skip(6).Take(3).ToDictionary(s => s.Address);
            FinalityVotePool.Received Second(FinalityVotePool.Received first)
            {
                var (v, s) = (first.Vote, twice[first.Vote.Voter]);
                var other = new FinalityVote
                {
                    ChainId = v.ChainId, SourceEpoch = v.SourceEpoch, SourceHash = v.SourceHash, TargetEpoch = v.TargetEpoch, Voter = v.Voter,
                    TargetHash = carried ? v.TargetHash : new string('d', 64), TargetCommitment = new string('e', 64),
                };
                return new FinalityVotePool.Received(other, SignatureService.CreateSignature(other.Text, s.Key, s.Pub));
            }
            await RunCommittee(Opens(80), _ => _seats.Take(9), (target, votes, tip) => votes.SelectMany(v =>
            {
                if (!twice.ContainsKey(v.Vote.Voter)) return new[] { (v, tip + 2) };
                var second = Second(v);
                if (carried) return new[] { (second, tip + 2) };
                Assert.Null(FinalityVotePool.Receive(second.Vote.Text, second.Signature));
                return Array.Empty<(FinalityVotePool.Received, long)>();
            }), NotBlamed);
            Assert.Equal((61, 62), (Finality.LastFinal()!.Epoch, Finality.LastJustified()!.Epoch));
        }

        /// <summary>
        /// The committee that held votes back is replaced. The new one is not blamed for them, from its first block on, and finality
        /// goes on with it. If it does the same, it is proven by what it held back itself.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANewCommittee_IsJudgedByItsOwnTerm(bool honest)
        {
            await NetworkWithCommittee();
            // It held back 63, 65, 67 and 69. Those for 63 the seats had not passed on yet: the third that counts is 69, whose time
            // was over when voting for 70 began.
            long? first = null;
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), tip => first ??= Finality.CommitteeCensorsVotes(tip) != null ? tip : null);
            Assert.Equal(Opens(70) + 1, first);
            var took = Globals.LastBlock.Height + 1;
            Assert.NotNull(Finality.CommitteeCensorsVotes(took - 1));

            var next = _seats.Skip(5).ToList();
            var me = _seats[0];                                                                   // one of the old committee: an elector now
            (Globals.ValidatorAddress, VreeService.LocalKey) = (me.Address, () => (me.Address, me.Key, me.Pub));
            PutInOffice(next, 1, took, VreeElection.EmergencyElectionChangeType);
            await RunCommittee(took, _ => _seats, Honest, NotBlamed);
            var answer = await Probe(next);
            Assert.True(answer.Ack, answer.Reason);
            if (honest)
            {
                await RunCommittee(Opens(95), _ => _seats, Honest, NotBlamed);
                Assert.True(Finality.LastFinal()!.Epoch >= 93);
                return;
            }
            long? from = null;
            await RunCommittee(Opens(90), _ => _seats, Dishonest(Carrying.EveryOther), tip => from ??= Finality.CommitteeCensorsVotes(tip) != null ? tip : null);
            Assert.True(from > Opens(81) && from <= Opens(83), $"proven from {from}");            // it held back 77, 79 and 81
            Assert.False((await Probe(next)).Ack);
        }

        /// <summary>
        /// A committee that carried no votes at all is replaced. The votes are still held as the new one starts, and it has the time
        /// any committee has to carry them: it is not blamed at its first block for what the last left out.
        /// </summary>
        [Fact]
        public async Task ANewCommittee_HasItsOwnTimeToCarryWhatTheLastLeftOut()
        {
            await NetworkWithCommittee();
            await RunCommittee(Opens(75), _ => _seats, (_, votes, _) => votes.Take(0).Select(v => (v, 0L)), tip => Finality.CommitteeCensorsVotes(tip)); // asked at every probe
            var took = Globals.LastBlock.Height + 1;
            Assert.StartsWith("no checkpoint justified", Finality.CommitteeCensorsVotes(took - 1));
            PutInOffice(_seats.Skip(5), 1, took, VreeElection.EmergencyElectionChangeType);
            await RunCommittee(Opens(90), _ => _seats, Honest, NotBlamed);
            Assert.True(Finality.LastFinal()!.Epoch >= 88);
        }

        /// <summary>What was held back before the seats passed votes on to the committee (Globals.SeatRollCallHeight) counts for nothing.</summary>
        [Fact]
        public async Task CheckpointsBeforeTheRollCall_DoNotCount()
        {
            await NetworkWithCommittee();
            Globals.SeatRollCallHeight = Opens(75);
            await RunCommittee(Opens(80), _ => _seats, Dishonest(Carrying.EveryOther), NotBlamed);
            await RunCommittee(Opens(83), _ => _seats, Dishonest(Carrying.EveryOther));
            Assert.EndsWith("epochs 79, 77, 75", Finality.CommitteeCensorsVotes(Opens(80) + 1) ?? "");
        }
    }
}
