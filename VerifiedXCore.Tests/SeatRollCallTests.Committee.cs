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
            /// <summary>The votes for every second checkpoint, in time, and those for the others in the last block that takes them: finality goes on, far behind.</summary>
            EveryOtherInTheLastBlock,
            /// <summary>Of eight checkpoints none for the second, fourth and sixth, and all in time for the others: two in a row become final, then none for six.</summary>
            StopAndGo,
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
                Carrying.EveryOtherInTheLastBlock => votes.Select(v => (v, target % 2 == 0 ? inTime : FinalityVote.HeightOf(target + Globals.FinalityVoteKeepEpochs + 1) - 1)),
                Carrying.StopAndGo => votes.Take((target - 61) % 8 is 2 or 4 or 6 ? 0 : votes.Count).Select(v => (v, inTime)),
                Carrying.SomeLate => (target % 3) switch { 0 => votes.Select(v => (v, inTime)), 1 => votes.Take(0).Select(v => (v, 0L)), _ => votes.Select(v => (v, late)) },
                _ => votes.Take(7).Select((v, i) => (v, i < 6 ? inTime : late)),
            };
        };

        /// <summary>A membership record that puts these seats in office from a block on.</summary>
        private static void PutInOffice(IEnumerable<Seat> members, long seq, long from, string changeType, Func<Seat, string>? ip = null)
        {
            var record = new CasterMembershipRecord
            {
                RecordSeq = seq, EffectiveFromHeight = from, PrevRecordHash = "prev" + seq, ChangeType = changeType,
                Casters = members.Select(s => new CasterInfo { Address = s.Address, PeerIP = ip?.Invoke(s) ?? "8.8.8.8", PublicKey = s.Pub }).OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
            };
            record.RecordHash = CasterMembershipStore.ComputeRecordHash(record);
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(record.RecordSeq, record);
            CasterMembershipStore.InvalidateCache();
        }

        /// <summary>The node's own clock.</summary>
        private static long _seconds;

        private List<Seat> Office => _seats.Take(5).ToList();

        /// <summary>
        /// The network, of ten or more, with its committee in office, seen by the node of the seat after them. The first checkpoints are
        /// carried as they should be: 61 is final.
        /// </summary>
        private async Task NetworkWithCommittee(int seats = 10)
        {
            await Network(seats, Start);
            (Globals.VreeActivationHeight, Globals.VrfSeedHeight, Globals.CertEnforceHeight) = (1, Start + Globals.VrfAnchorLagBlocks, 1); // an election's seed is block Start's
            Globals.CommitmentFormatV3Height = Start;                                             // a node deletes the votes no rule reads any more
            CasterMembershipStore.InvalidateCache();
            VreeService.ResetForTests();
            PutInOffice(Office, 0, Start, "Genesis");
            var me = _seats[5];
            Globals.ValidatorAddress = me.Address;
            VreeService.LocalKey = () => (me.Address, me.Key, me.Pub);
            VreeService.HttpGet = (_, _) => Task.FromResult<string?>(null);
            SeatRollCallService.Seconds = () => _seconds;
            await RunCommittee(Opens(62) + 3, _ => _seats, Honest);
            Assert.Equal(61, Finality.LastFinal()!.Epoch);
        }

        /// <summary>
        /// Runs the chain through <paramref name="until"/>. Each seat of <paramref name="voting"/> votes for a checkpoint from the newest
        /// justified one, as voting opens or <paramref name="delay"/> blocks later, and this node hears it; the blocks carry what
        /// <paramref name="plan"/> says and what is added to <paramref name="due"/>. This node takes a turn of its vote loop at every block
        /// but those of <paramref name="noTurn"/>; <paramref name="atTip"/> is asked after each. A block comes twelve seconds after the one
        /// before it, or as many as <paramref name="seconds"/> says for its height; with <paramref name="back"/> it is noted as dated that many seconds before it came.
        /// </summary>
        private static async Task RunCommittee(long until, Func<long, IEnumerable<Seat>> voting, Plan plan, Action<long>? atTip = null, Func<Seat, long>? delay = null,
            Func<long, bool>? noTurn = null, List<(FinalityVotePool.Received Vote, long At)>? due = null, Func<long, long>? seconds = null, Func<long, long>? back = null)
        {
            due ??= new List<(FinalityVotePool.Received Vote, long At)>();
            for (var h = Globals.LastBlock.Height + 1; h <= until; h++)
            {
                if (noTurn?.Invoke(h - 1) != true) await FinalityVoteService.StepAsync();
                var target = FinalityVoteService.TargetEpochAt(h - 1);
                if (target > Finality.FirstEpoch && Finality.LastJustified()!.Epoch is var source && source < target)
                {
                    var votes = voting(target).Where(s => h - 1 == Opens(target) + (delay?.Invoke(s) ?? 0)).Select(s => Vote(s, source, target)).ToList();
                    foreach (var v in votes) Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature));
                    if (votes.Count > 0) due.AddRange(plan(target, votes, h - 1));
                }
                var now = due.Where(d => d.At == h).Select(d => d.Vote).ToList();
                _seconds += seconds?.Invoke(h) ?? 12;
                await Apply(h, now.Count > 0 ? new[] { VotesTx(now, h) } : Array.Empty<Transaction>());
                VreeElection.NoteArrival(h, _seconds, back == null ? null : _seconds - back(h));  // as the node does when it takes a block
                atTip?.Invoke(h);
            }
            await FinalityVoteService.StepAsync();
        }

        /// <summary>The answer of this validator to a committee member's probe with the tip, certified by three of the committee.</summary>
        private static Task<VreeProbeAnswer> Probe(List<Seat> committee) => VreeService.AnswerProbeAsync(ProbeOf(committee, Globals.LastBlock), null);

        /// <summary>The first committee member's probe with a block, certified by three of the committee.</summary>
        private static VreeProbe ProbeOf(List<Seat> committee, Block block)
        {
            var message = ConsensusMessageFormatter.FormatAttestationV1(block.Height, block.Hash, committee[0].Address, block.PrevHash);
            return new VreeProbe
            {
                Height = block.Height, Hash = block.Hash, PrevHash = block.PrevHash, Validator = committee[0].Address, Version = 4, Prober = committee[0].Address,
                Certificate = new ConsensusCertificate
                {
                    BlockHeight = block.Height, BlockHash = block.Hash, WinnerAddress = committee[0].Address, PrevHash = block.PrevHash,
                    Attestations = committee.Take(3).Select(s => new CasterAttestation { CasterAddress = s.Address, Signature = SignatureService.CreateSignature(message, s.Key, s.Pub) }).ToList(),
                },
            };
        }

        /// <summary>This validator's answer for rung 0 when the tip has stood for seven minutes and the committee still answers.</summary>
        private static VreeSignatureAnswer Elect()
        {
            Globals.LastBlock.Timestamp = Globals.LastBlockAddedTimestamp = TimeUtil.GetTime() - 420;
            VreeElection.ClearCachesForTests();
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: false);
            return VreeService.AnswerSignature(Globals.LastBlock.Height, 0);
        }

        /// <summary>The node holds no proof against the committee: it acknowledges it, and signs no early end of its term.</summary>
        private static void NotBlamed(long tip)
        {
            Assert.Null(Finality.CommitteeCensorsVotes(tip));
            Assert.Null(Finality.CommitteeStopsFinality(tip));
        }

        /// <summary>
        /// For a node that was behind three times or more while finality stood still, and took the blocks it had missed a second each. It
        /// acknowledges the committee. It would sign the early end of the term, as blocks that come so fast are what a committee
        /// makes that leaves no time for votes: it is wrong alone, and two thirds of the electors must agree.
        /// </summary>
        private static void StillAcknowledged(long tip) => Assert.Null(Finality.CommitteeCensorsVotes(tip));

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
        /// The committee lets a checkpoint become final now and then, so that finality goes on far behind the tip. A validator holds the proof
        /// once votes it passed on were held back for three checkpoints, whichever became final since: it acknowledges the committee
        /// no more, and signs the election of another.
        /// </summary>
        [Theory]
        [InlineData(Carrying.EveryOtherInTheLastBlock, 70, 78, 70)]
        [InlineData(Carrying.StopAndGo, 74, 77, 69)]
        public async Task ACommitteeThatKeepsFinalityFarBehind_IsReplaced(Carrying how, long provenAfter, long until, long lastFinal)
        {
            await NetworkWithCommittee();
            long? first = null;
            await RunCommittee(Opens(until) - 1, _ => _seats, Dishonest(how), tip => first ??= Finality.CommitteeCensorsVotes(tip) != null ? tip : null);
            Assert.Equal(Opens(provenAfter) + 1, first);
            Assert.Equal(lastFinal, Finality.LastFinal()!.Epoch);                                 // it was 61 when the committee began

            var answer = await Probe(Office);
            Assert.False(answer.Ack);
            Assert.StartsWith("finality:", answer.Reason);
            var signed = Elect();
            Assert.True(signed.Signature.Length > 0, signed.Refusal);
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
        /// In an outage enough seats vote at every second checkpoint only. All are back for a few checkpoints and finality goes on,
        /// then four go again. The committee carried every vote it got, also those for the checkpoints before the last final one,
        /// which no rule reads any more: it is not blamed for them, at any block of the second outage.
        /// </summary>
        [Theory]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task AnHonestCommittee_IsNotReplaced_InASecondOutageSoonAfterTheFirst(int checkpointsBetween)
        {
            await NetworkWithCommittee();
            await RunCommittee(Opens(100), t => (t < 78 && t % 2 == 1) || t >= 78 + checkpointsBetween ? _seats.Take(6) : _seats, Honest, NotBlamed);
            Assert.Equal(76 + checkpointsBetween, Finality.LastFinal()!.Epoch);
            var answer = await Probe(Office);
            Assert.True(answer.Ack, answer.Reason);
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
            Assert.Equal(4, Finality.Need(Finality.VotersFor(62, 63).Count));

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

        /// <summary>The committee carries each vote this node passes on to it two blocks later.</summary>
        private static void CarryWhatIsPassedOn(List<(FinalityVotePool.Received Vote, long At)> due) => FinalityVoteService.Post = (_, json) =>
        {
            var m = Newtonsoft.Json.JsonConvert.DeserializeObject<FinalityVoteMessage>(json)!;
            Assert.True(FinalityVote.TryParse(m.Text, out var v, out _));
            lock (due) if (due.All(d => d.Vote.Vote.Text != v!.Text)) due.Add((new FinalityVotePool.Received(v!, m.Signature), Globals.LastBlock.Height + 2));
            return Task.FromResult<string?>("held");
        };

        /// <summary>
        /// Three seats are away and the committee carries the votes of six, one fewer than needed. The tenth shows its vote to every seat
        /// but the committee's, in time or too late for the seats to pass it on. Passed on it is carried and finality goes on; too
        /// late it is no proof, however long the outage lasts.
        /// </summary>
        [Theory]
        [InlineData(4)]
        [InlineData(5)]
        public async Task AVoteShownToAllButTheCommittee_IsNoProofAgainstIt(long shownAfter)
        {
            await NetworkWithCommittee();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            CarryWhatIsPassedOn(due);
            var hiding = _seats[9].Address;
            await RunCommittee(Opens(95), _ => _seats.Take(6).Append(_seats[9]), (_, votes, tip) => votes.Where(v => v.Vote.Voter != hiding).Select(v => (v, tip + 2)), NotBlamed,
                s => s.Address == hiding ? shownAfter : 0, due: due);
            Assert.Equal(shownAfter == 4, due.Any(d => d.Vote.Vote.Voter == hiding));
            Assert.Equal(shownAfter == 4, Finality.LastFinal()!.Epoch >= 90);
        }

        /// <summary>
        /// Of sixty seats, forty needed, twenty are away and eighteen show their votes to this node alone, which passes on sixteen a
        /// turn. With a turn at every block the committee gets them all, and finality goes on. With one turn in time it gets sixteen, as
        /// what is sent later is lost: the other two are no proof against it, whether every second checkpoint is justified or none.
        /// </summary>
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task VotesThisNodeHadNoTimeToPassOn_AreNoProofAgainstTheCommittee(bool turnAtEveryBlock, bool everySecondJustified)
        {
            await NetworkWithCommittee(60);
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            CarryWhatIsPassedOn(due);
            var carries = FinalityVoteService.Post;
            static long After(long tip) => tip - Opens(FinalityVoteService.TargetEpochAt(tip));
            FinalityVoteService.Post = (ip, json) => turnAtEveryBlock || After(Globals.LastBlock.Height) == 5 ? carries(ip, json) : Task.FromResult<string?>(null);
            var hiding = _seats.Skip(22).Take(18).Select(s => s.Address).ToHashSet();
            await RunCommittee(Opens(78), _ => _seats.Take(40), (target, votes, tip) => votes.Where(v => !hiding.Contains(v.Vote.Voter) || (everySecondJustified && target % 2 == 0)).Select(v => (v, tip + 2)), NotBlamed,
                noTurn: tip => !turnAtEveryBlock && After(tip) is > 5 and < 9, due: due);
            Assert.True(due.Count(d => hiding.Contains(d.Vote.Vote.Voter)) > 0);
            Assert.Equal(turnAtEveryBlock, Finality.LastFinal()!.Epoch > 62);
        }

        /// <summary>
        /// A committee of thirty seats, twenty needed, carries none of the votes for every second checkpoint. This node has one turn in time
        /// to pass sixteen of them on: all it heard count, as so many do not hide theirs.
        /// </summary>
        [Fact]
        public async Task MoreVotesThanThisNodeHadTimeToPassOn_AreAProof_WhenNoneIsCarried()
        {
            await NetworkWithCommittee(30);
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), noTurn: tip => tip - Opens(FinalityVoteService.TargetEpochAt(tip)) is > 5 and < 9);
            Assert.StartsWith("nothing became final", Finality.CommitteeCensorsVotes(Globals.LastBlock.Height));
        }

        /// <summary>
        /// A proof stands on three checkpoints. The tip stands still, and this node hears a second vote of four of the ten voters for one of
        /// them: the six left are too few, so it holds no proof any more and acknowledges the committee again.
        /// </summary>
        [Fact]
        public async Task ASecondVoteHeardLater_TakesTheProofBack()
        {
            await NetworkWithCommittee();
            await RunCommittee(Opens(70) + 1, _ => _seats, Dishonest(Carrying.EveryOther));
            var tip = Globals.LastBlock.Height;
            Assert.EndsWith("epochs 69, 67, 65", Finality.CommitteeCensorsVotes(tip) ?? "");
            Assert.False((await Probe(Office)).Ack);
            foreach (var s in _seats.Skip(6))
            {
                var second = NoBlockTakes(FinalityVotePool.Held(s.Address, 69).Single(), s, 'd');
                Assert.Null(FinalityVotePool.Receive(second.Vote.Text, second.Signature));
            }
            Assert.Equal(tip, Globals.LastBlock.Height);
            NotBlamed(tip);
            var answer = await Probe(Office);
            Assert.True(answer.Ack, answer.Reason);
        }

        /// <summary>
        /// This node was behind at three checkpoints and passed their votes on too late. Then its chain is set back by more than a
        /// checkpoint. What it passed on by the tip it had before does not become in time by that.
        /// </summary>
        [Fact]
        public async Task ARollback_MakesNothingPassedOnInTime()
        {
            await NetworkWithCommittee();
            var cut = _seats.Skip(5).Select(s => s.Address).ToHashSet();
            static bool Behind(long tip) => FinalityVoteService.TargetEpochAt(tip) is var t && t % 2 == 1 && tip > Opens(t);
            await RunCommittee(Opens(74), _ => _seats, (target, votes, tip) => votes.Where(v => target % 2 == 0 || !cut.Contains(v.Vote.Voter)).Select(v => (v, tip + 2)), StillAcknowledged,
                noTurn: tip => Behind(tip) && FinalityVoteService.TargetEpochAt(tip - 6) != FinalityVoteService.TargetEpochAt(tip), seconds: h => Behind(h - 1) ? 1 : 12);
            var tip = Globals.LastBlock;
            Globals.LastBlock = BlockchainData.GetBlockByHeight(Opens(67) - 1)!;                  // for one look of its loop
            await FinalityVoteService.StepAsync();
            Globals.LastBlock = tip;
            await RunCommittee(tip.Height + 2, _ => _seats.Take(0), Honest, StillAcknowledged);
        }

        /// <summary>
        /// This node holds a proof. Its chain is set back by more than a checkpoint and comes back to the same tip, and it is not asked
        /// meanwhile. It forgot what it had passed on, so it holds no proof any more, until the committee holds votes back for three
        /// more checkpoints.
        /// </summary>
        [Fact]
        public async Task ARollbackToTheSameTipAgain_TakesTheProofBack()
        {
            await NetworkWithCommittee();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(Opens(70) + 1, _ => _seats, Dishonest(Carrying.EveryOther), due: due);
            var tip = Globals.LastBlock;
            Assert.EndsWith("epochs 69, 67, 65", Finality.CommitteeCensorsVotes(tip.Height) ?? "");
            Assert.False((await Probe(Office)).Ack);
            Globals.LastBlock = BlockchainData.GetBlockByHeight(Opens(67) - 1)!;                  // for one look of its loop
            await FinalityVoteService.StepAsync();
            Globals.LastBlock = tip;
            NotBlamed(tip.Height);
            var answer = await Probe(Office);
            Assert.True(answer.Ack, answer.Reason);
            await RunCommittee(Opens(76) + 1, _ => _seats, Dishonest(Carrying.EveryOther), due: due);
            Assert.EndsWith("epochs 75, 73, 71", Finality.CommitteeCensorsVotes(Globals.LastBlock.Height) ?? "");
        }

        /// <summary>
        /// The blocks after each checkpoint come so fast that every vote is heard too late to be passed on. A committee that carries none is
        /// replaced all the same: so many voters do not hide theirs.
        /// </summary>
        [Fact]
        public async Task VotesAllHeardLate_AndNoneCarried_AreAProof()
        {
            await NetworkWithCommittee();
            await RunCommittee(Opens(75), _ => _seats, (_, votes, _) => votes.Take(0).Select(v => (v, 0L)), tip => Finality.CommitteeCensorsVotes(tip), _ => 5);
            Assert.StartsWith("no checkpoint justified", Finality.CommitteeCensorsVotes(Globals.LastBlock.Height));
        }

        /// <summary>
        /// For each checkpoint whose votes it holds back the committee makes the six blocks up to the opening of voting at once, so this
        /// node's loop takes no turn in them and sees the tip jump. It is replaced as one that does not.
        /// </summary>
        [Fact]
        public async Task BlocksMadeManyAtOnce_DoNotHideWhatIsHeldBack()
        {
            await NetworkWithCommittee();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), noTurn: tip => FinalityVoteService.TargetEpochAt(tip + 6) is var t && t % 2 == 1 && tip > Opens(t) - 6 && tip < Opens(t));
            var answer = await Probe(Office);
            Assert.False(answer.Ack);
            Assert.StartsWith("finality:", answer.Reason);
        }

        /// <summary>
        /// At ten blocks a checkpoint, and blocks as fast as casters make them, the time left to carry what is passed on is short, and still
        /// enough for a proof.
        /// </summary>
        [Fact]
        public async Task AtTheFastestPaceOfCasters_WhatIsHeldBackIsProven()
        {
            await NetworkWithCommittee();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), seconds: _ => Globals.BlockTimeMin / 1_000);
            Assert.StartsWith("nothing became final", Finality.CommitteeCensorsVotes(Globals.LastBlock.Height));
        }

        /// <summary>
        /// Five seats, this node's among them, are cut off from the others at every second checkpoint until voting for the next has begun.
        /// They hear each other's votes in time, by their own tip, and the committee never gets them. This node had no turn to pass
        /// them on in, or one as the blocks it missed came in, a second each. It does not blame the committee.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ANodeThatWasCutOff_DoesNotBlameTheCommittee(bool turnWhileCatchingUp)
        {
            await NetworkWithCommittee();
            var cut = _seats.Skip(5).Select(s => s.Address).ToHashSet();
            static bool Behind(long tip) => FinalityVoteService.TargetEpochAt(tip) is var t && t % 2 == 1 && tip > Opens(t);
            await RunCommittee(Opens(90), _ => _seats, (target, votes, tip) => votes.Where(v => target % 2 == 0 || !cut.Contains(v.Vote.Voter)).Select(v => (v, tip + 2)), StillAcknowledged,
                noTurn: tip => Behind(tip) && !(turnWhileCatchingUp && FinalityVoteService.TargetEpochAt(tip - 6) == FinalityVoteService.TargetEpochAt(tip)), seconds: h => Behind(h - 1) ? 1 : 12);
            Assert.Equal(61, Finality.LastFinal()!.Epoch);
        }

        /// <summary>
        /// Five seats, this node's among them, are cut off at one checkpoint, and the committee never gets their votes for it. Four of
        /// them stay away after that. It carries the six votes a checkpoint it gets, one fewer than needed: not a proof against it,
        /// though the five are more than a third of the voters.
        /// </summary>
        [Fact]
        public async Task ANodeThatWasCutOffOnce_DoesNotBlameTheCommittee_InTheOutageAfter()
        {
            await NetworkWithCommittee();
            var cut = _seats.Skip(5).Select(s => s.Address).ToHashSet();
            await RunCommittee(Opens(75), t => t <= 64 ? _seats : _seats.Take(6), (target, votes, tip) => votes.Where(v => target != 64 || !cut.Contains(v.Vote.Voter)).Select(v => (v, tip + 2)), NotBlamed,
                noTurn: tip => tip > Opens(64) && tip <= Opens(65));
            Assert.True(Finality.LastJustified()!.Epoch <= 64);
            Assert.True((await Probe(Office)).Ack);
        }

        /// <summary>
        /// Seven seats vote from a justified checkpoint older than the newest, and show it to all but the committee. The seats do not pass such
        /// votes on, so they are no proof.
        /// </summary>
        [Fact]
        public async Task VotesFromAnOlderSource_AreNoProofAgainstTheCommittee()
        {
            await NetworkWithCommittee();
            Assert.Equal(62, Finality.LastJustified()!.Epoch);
            for (var h = Globals.LastBlock.Height + 1; h <= Opens(80); h++)
            {
                await FinalityVoteService.StepAsync();
                var target = FinalityVoteService.TargetEpochAt(h - 1);
                if (h - 1 == Opens(target))
                    foreach (var v in _seats.Skip(3).Select(s => Vote(s, 61, target))) Assert.Null(FinalityVotePool.Receive(v.Vote.Text, v.Signature));
                _seconds += 12;
                await Apply(h);
                NotBlamed(h);
            }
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
        /// Three seats fill the committee's room for their votes with ones no block takes and show everyone else the good one, each once.
        /// That is two votes for a checkpoint: they are slashed for it, and count against the committee no more.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task VotersSlashedSince_AreNoProofAgainstTheCommittee(bool everySecondJustified)
        {
            await NetworkWithCommittee();
            var bad = _seats.Skip(7).ToList();
            var used = 0;
            var slash = new List<(string Voter, long At)>();
            await RunCommittee(Opens(76), t => _seats.Take(6).Concat(t < 67 ? Array.Empty<Seat>() : t % 2 == 1 || everySecondJustified ? bad.Skip(used).Take(1) : Array.Empty<Seat>()), (t, votes, tip) =>
            {
                var hidden = t % 2 == 1 ? votes.Skip(6).ToList() : new List<FinalityVotePool.Received>();
                foreach (var v in hidden) { slash.Add((v.Vote.Voter, Opens(t) + 8)); used++; }
                return votes.Except(hidden).Select(v => (v, tip + 2));
            }, h =>
            {
                foreach (var (voter, _) in slash.Where(x => x.At == h))
                {
                    var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                    var row = bonds.FindById(voter);
                    row.SlashedAtHeight = h;
                    bonds.Update(row);
                }
                NotBlamed(h);
            });
            Assert.Equal(3, used);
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
