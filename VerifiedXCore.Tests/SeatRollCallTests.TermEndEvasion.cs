using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The early end of a committee's term (Globals.EarlyTermEndHeight): what a committee does to get around it, and nodes the order finds
    /// behind, just started or short of a snapshot.
    /// </summary>
    public partial class SeatRollCallTests
    {
        // ── Votes with no time to be carried ────────────────────────────────────────────────────────────────

        /// <summary>Whether a block is in the first (0) or second (5) half of its checkpoint's voting.</summary>
        private static bool InHalf(long h, long half, Func<long, bool>? of = null) => FinalityVoteService.TargetEpochAt(h - 1) is var t && of?.Invoke(t) != false && h > Opens(t) + half && h <= Opens(t) + half + 5;

        /// <summary>
        /// The committee hurries through half of every checkpoint's voting and carries the votes once voting for the next has begun: each
        /// checkpoint is justified, too late to make one final, and no vote was held back that this node could have passed on in time.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(5, 1)]
        [InlineData(5, 5)]
        public async Task ACommitteeThatHurries_AndCarriesTheVotesLate_IsReplaced(long half, long seconds)
        {
            await NetworkThatEndsTerms();
            long? proven = null;
            await RunCommittee(Opens(75), _ => _seats, (target, votes, tip) => votes.Select(v => (v, Opens(target + 1) + (half == 0 ? 7 : 3))), tip =>
            {
                StillAcknowledged(tip);
                if (Finality.CommitteeStopsFinality(tip) != null) proven ??= tip;
            }, delay: _ => half == 0 ? 5 : 0, seconds: h => InHalf(h, half) ? seconds : 12);
            Assert.True(Finality.LastFinal()!.Epoch <= 62);
            Assert.True(Finality.Checkpoint(73) is { Justified: true } late && late.JustifiedAtHeight > Opens(74));
            Assert.InRange(proven ?? long.MaxValue, 670, Opens(69));                               // as soon as finality has stood still for six checkpoints
            await WithSeats(async _ => await TermEndService.TickAsync());
            Assert.Equal(782, TermEnd.Standing()?.EndsAt);
        }

        /// <summary>
        /// Every second checkpoint is justified in time and the one before it is not, as the committee hurried from the second half of its voting into
        /// the first of the next. The hurry counts for that one, not for the one that was justified.
        /// </summary>
        [Fact]
        public async Task AHurryThatReachesIntoAJustifiedCheckpoint_CountsForTheOneBefore()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, (target, votes, tip) => votes.Take(target % 2 == 0 ? 10 : 0).Select(v => (v, tip + 2)), StillAcknowledged,
                seconds: h => InHalf(h, 5, t => t % 2 == 1) || InHalf(h, 0, t => t % 2 == 0) ? 1 : 12);
            Assert.True(Finality.Checkpoint(72) is { Justified: true } inTime && inTime.JustifiedAtHeight <= Opens(73));
            Assert.Contains("the blocks for the votes on epochs 73, 71, 69 came", Finality.CommitteeStopsFinality(Globals.LastBlock.Height));
        }

        /// <summary>Every second checkpoint lacks votes and the others are justified in time, though the blocks after their votes came fast: nothing was kept from being carried.</summary>
        [Fact]
        public async Task AHurryAfterTheVotesWereCarried_IsNoProof()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), t => t % 2 == 0 ? _seats : _seats.Take(5), Honest, NotBlamed, seconds: h => InHalf(h, 5, t => t % 2 == 0) ? 1 : 12);
            Assert.True(Finality.LastFinal()!.Epoch <= 62);
        }

        /// <summary>
        /// The committee keeps the pace while finality goes on, then hurries without a break: all of its blocks come in one go, as they do to a node
        /// that was behind. But no wait came before them, or one too short for them to have been made meanwhile. After twelve checkpoints each counts.
        /// </summary>
        [Theory]
        [InlineData(1, 12)]
        [InlineData(6, 12)]
        [InlineData(5, 290)]
        public async Task ACommitteeThatHurriesWithoutABreak_IsReplaced(long seconds, long waits)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(66), _ => _seats, Honest, NotBlamed);
            await RunCommittee(Opens(80), _ => _seats, (_, votes, _) => votes.Take(0).Select(v => (v, 0L)), StillAcknowledged, delay: _ => 5, seconds: h => h == Opens(66) + 1 ? waits : seconds);
            Assert.StartsWith("nothing became final since epoch 64, and the blocks for the votes on epochs 78, 77, 76 came", Finality.CommitteeStopsFinality(Globals.LastBlock.Height));
            await WithSeats(async _ => await TermEndService.TickAsync());
            Assert.Equal(832, TermEnd.Standing()?.EndsAt);
        }

        /// <summary>
        /// An honest committee, and electors that were behind while finality stood still: nothing reached them, and then the blocks they had missed came
        /// a second each. However many they missed, one time or two is no proof; nor if they were behind before finality stopped, or paused
        /// for a minute while they caught up, which is still the one time. Behind three times in one standstill they are mistaken.
        /// </summary>
        [Theory]
        [InlineData(new long[] { 63, 72 }, 0, true)]
        [InlineData(new long[] { 63, 67, 68, 72 }, 0, true)]
        [InlineData(new long[] { 65, 67, 69, 71 }, 0, true)]
        [InlineData(new long[] { 63, 72 }, 60, true)]
        [InlineData(new long[] { 63, 73 }, 60, true)]
        [InlineData(new long[] { 65, 66, 67, 68, 69, 70 }, 0, false)]
        public async Task ElectorsThatWereBehind_DoNotEndAnHonestTerm(long[] fromTo, long pause, bool honest)
        {
            await NetworkThatEndsTerms();
            var behind = fromTo.Chunk(2).Select(c => (From: Opens(c[0]) + 1, To: Opens(c[1]))).ToList();
            long Comes(long h) => behind.FirstOrDefault(b => h >= b.From && h <= b.To) is not { From: > 0 } b ? 12 : h == b.From ? 12 * (b.To - b.From + 1) : h == Opens(67) + 3 ? 1 + pause : 1;
            await RunCommittee(Opens(64), _ => _seats, Honest, StillAcknowledged, seconds: Comes);
            Assert.Equal(63, Finality.LastJustified()!.Epoch);
            await RunCommittee(Opens(74), _ => _seats.Take(5), Honest, StillAcknowledged, seconds: Comes);     // votes of half the seats: no checkpoint is justified
            Assert.Equal(honest, Finality.CommitteeStopsFinality(Globals.LastBlock.Height) == null);
            Assert.Equal(honest ? "no proof against the committee" : "", TermEndService.AnswerSignature(740).Refusal);
        }

        /// <summary>An honest committee's slowest round next to a quick one: five blocks came in 38 seconds. No proof.</summary>
        [Fact]
        public async Task AnUnevenPace_IsNoHurry()
        {
            await NetworkThatEndsTerms();
            static long Lasts(long h) => h == Opens(FinalityVoteService.TargetEpochAt(h)) ? 15 : 3;
            await RunCommittee(Opens(75), _ => _seats.Take(6), Honest, NotBlamed, seconds: h => 10 + Lasts(h) - Lasts(h - 1));
        }

        /// <summary>
        /// The committee hurries now and then, further apart than votes are kept for: every checkpoint of a whole standstill counts, but none
        /// that was justified in time, and none before the last final one.
        /// </summary>
        [Theory]
        [InlineData(new long[] { 65, 72 }, false)]
        [InlineData(new long[] { 65, 72, 83 }, true)]
        [InlineData(new long[] { 60, 72, 83 }, false)]
        public async Task HurriesFarApart_CountForAsLongAsFinalityStandsStill(long[] hurried, bool replaced)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(86), _ => _seats.Take(5), Honest, StillAcknowledged, seconds: h => InHalf(h, 0, hurried.Contains) ? 1 : 12);
            Assert.Equal(replaced, Finality.CommitteeStopsFinality(Globals.LastBlock.Height) != null);
        }

        /// <summary>
        /// An honest committee, and electors that took blocks slower than it made them, so that nothing became final, and caught up a second a block. No proof,
        /// though nothing ever stood still for them.
        /// </summary>
        [Fact]
        public async Task ElectorsThatFellBehindBitByBit_DoNotEndAnHonestTerm()
        {
            await NetworkThatEndsTerms();
            long made = _seconds, clock = _seconds;
            long Comes(long h)
            {
                var before = clock;
                made += 12;
                return (clock = h > Opens(63) && h <= Opens(63) + 50 ? before + 25 : Math.Max(made, before + 1)) - before;
            }
            await RunCommittee(Opens(74), t => t < 63 ? _seats : _seats.Take(5), Honest, StillAcknowledged, seconds: Comes);
            Assert.Equal((made, 62), (clock, Finality.LastJustified()!.Epoch));
            Assert.Null(Finality.CommitteeStopsFinality(Globals.LastBlock.Height));
        }

        /// <summary>
        /// The node goes back one block, as it does for a second certified one, and the time of the block it went back to is gone. The committee's hurry from there
        /// on is no less one.
        /// </summary>
        [Fact]
        public async Task AHurryAfterTheNodeWentBackABlock_IsAProof()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(66) + 5, _ => _seats, Honest);
            await TakeSnapshot();
            await RunCommittee(Opens(66) + 6, _ => _seats, Honest);
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Null(VreeElection.ArrivalAt(Opens(66) + 5));
            await RunCommittee(Opens(80), _ => _seats, (_, votes, _) => votes.Take(0).Select(v => (v, 0L)), StillAcknowledged, seconds: _ => 1);
            Assert.Contains("came too fast to carry them", Finality.CommitteeStopsFinality(Globals.LastBlock.Height));
        }

        /// <summary>
        /// At fifty blocks a checkpoint, as on the main network: 25 blocks take an honest committee 250 seconds or more. Over 40 checkpoints it hurries
        /// all the time, also after it stopped for as long as it can without an election or made slow blocks for hours, or takes turns; at five
        /// seconds a block it leaves time for votes. A node that was behind for hours takes them all at once, in part slowly, with pauses.
        /// </summary>
        [Theory]
        [InlineData("honest", 0)]
        [InlineData("two seconds a block", 3)]
        [InlineData("two seconds a block after a stop", 3)]
        [InlineData("two seconds a block after slow ones", 3)]
        [InlineData("two seconds a block after many stops", 3)]
        [InlineData("two seconds and five in turn", 3)]
        [InlineData("five seconds a block", 0)]
        [InlineData("behind", 1)]
        [InlineData("behind a quick committee", 1)]
        [InlineData("behind, slowly in part", 1)]
        [InlineData("behind, and it did not note all before", 1)]
        [InlineData("behind, with pauses", 1)]
        [InlineData("behind, and again at once", 1)]
        [InlineData("behind, and again before it caught up", 1)]
        public async Task AHurryAtFiftyBlocksACheckpoint(string how, int counted)
        {
            await NetworkThatEndsTerms();
            Globals.FinalityEpochBlocks = 50;
            var (first, last) = (Opens(60) + 1, Opens(100));
            var at = 0L;
            for (var h = first - 1_300; h <= last; h++)
            {
                var half = (h - first) / 25;
                at += how switch
                {
                    "two seconds a block after slow ones" when h < first => 60,
                    "two seconds a block after many stops" when h < first && h >= first - 125 => (first - h) % 25 < 15 ? 300 : 1,
                    "behind, and again at once" when h == first || h == first + 10 => 6 * (last - first),
                    "behind, and again before it caught up" when h == first || h == first + 300 => 6 * (last - first),
                    _ when h < first => 12,
                    "honest" => half % 7 == 0 ? 10 : 14,
                    "two seconds a block after a stop" when h == first => 299,
                    "two seconds and five in turn" => half % 2 == 0 ? 2 : 5,
                    "five seconds a block" => 5,
                    _ when how.StartsWith("two seconds") => 2,
                    _ when h == first && !how.Contains("again") && !how.EndsWith("before") => (how.EndsWith("quick committee") ? 10 : 12) * (last - first),
                    "behind, slowly in part" => half % 3 == 0 ? 4 : 1,
                    "behind, with pauses" => h % 300 == 0 ? 400 : 1,
                    _ => 1,
                };
                if (how.EndsWith("not note all before") && h < first)
                {
                    if (h == first - 9) at += 12 * (last - first);
                    if (h < first - 5 && h > first - 9) continue;
                }
                VreeElection.NoteArrival(h, at);
            }
            Assert.Equal(counted, SeatRollCallService.Hurried(newest: 99, final: 55, term: Start).Count);
            Assert.Equal(Math.Min(counted, 2), SeatRollCallService.Hurried(newest: 99, final: 97, term: Start).Count);
            Assert.Equal(Math.Min(counted, 2), SeatRollCallService.Hurried(newest: 99, final: 55, term: Opens(98)).Count);
        }

        /// <summary>
        /// Slow blocks and then fast ones look the same from a committee as to a node that fell behind bit by bit, and a node that did not note when it took the blocks
        /// before cannot tell: twelve checkpoints of them count once, and of more each counts.
        /// </summary>
        [Theory]
        [InlineData(12, 0, 1)]
        [InlineData(13, 0, 3)]
        [InlineData(12, 25, 1)]
        [InlineData(13, 25, 3)]
        [InlineData(12, 2_500, 1)]
        [InlineData(13, 2_500, 3)]
        public async Task WhatCameBefore_ExplainsNoMoreThanTwelveCheckpoints(long checkpoints, long notNoted, int counted)
        {
            await NetworkThatEndsTerms();
            Globals.FinalityEpochBlocks = 50;
            var (at, last) = (0L, Opens(100));
            for (var h = last - 2_500; h <= last; h++)
            {
                at += h > last - checkpoints * 50 ? 1 : notNoted == 0 ? 25 : 12;
                if (h > last - checkpoints * 50 || h <= last - checkpoints * 50 - notNoted) VreeElection.NoteArrival(h, at);
            }
            Assert.Equal(counted, SeatRollCallService.Hurried(newest: 99, final: 55, term: Start).Count);
        }

        // ── An election the committee would put off ─────────────────────────────────────────────────────────

        /// <summary>An order that ends the term before 782 stands, and the committee has made the blocks up to <paramref name="until"/>.</summary>
        private async Task OrderStands(long until, bool snapshots = false, long? past = null)
        {
            await NetworkThatEndsTerms();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), snapshots ? Snapshots : null, due: due);
            Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
            await RunCommittee(until, _ => _seats, Dishonest(Carrying.EveryOther), snapshots ? Snapshots : null, due: due);
        }

        private List<Seat> MembersOf(CasterMembershipRecord record) => _seats.Where(s => record.Casters.Any(c => c.Address == s.Address)).ToList();

        /// <summary>
        /// The committee stops before the last block of its term and still answers: with nothing more, with the certificate of a next block it gives nobody,
        /// or with a second certified block beside the tip. The electors elect another where it stopped all the same, and their first block is taken there.
        /// </summary>
        [Theory]
        [InlineData(781, "nothing")]
        [InlineData(781, "a certificate")]
        [InlineData(781, "a second block")]
        [InlineData(780, "nothing")]
        [InlineData(780, "a certificate")]
        [InlineData(766, "a certificate")]
        public async Task ACommitteeThatStopsShortOfTheEnd_IsReplacedThere(long stopsAt, string shows)
        {
            await OrderStands(stopsAt - 1);
            var beside = RealBlock(Office);
            await RunCommittee(stopsAt, _ => _seats.Take(0), Honest);
            var probe = shows == "a second block" ? beside : RealBlock(Office);
            Assert.NotEqual(beside.Hash, Globals.LastBlock.Hash);
            if (shows != "nothing") await VreeService.AnswerProbeAsync(ProbeOf(Office, probe), null);
            VreeService.NoteEvidence(probe.Height, probe.Hash, by: null);
            Assert.False(VreeService.HasEvidenceAgainst(Globals.LastBlock.Height, Globals.LastBlock.Hash));

            var (elected, refusals) = ElectedAtTheTip(Outside);
            Assert.True(elected != null, string.Join(" | ", refusals));
            Assert.Equal(stopsAt + 1, elected!.EffectiveFromHeight);
            var (taken, step) = await Takes(RealBlock(MembersOf(elected), elected));
            Assert.True(taken, step);
            Assert.Null(TermEnd.Standing());
            Assert.Equal(stopsAt + 1, TermEnd.ElectionAbove(750));
            Assert.Null(TermEnd.ElectionAbove(stopsAt + 1));
        }

        /// <summary>
        /// Without an order all of that keeps the electors from signing, as ever. With one that came after the certificate was seen, or a maintenance
        /// hold the committee signed at the last moment, they sign.
        /// </summary>
        [Fact]
        public async Task OnlyAnOrder_SetsAsideWhatTheCommitteeShows()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, (target, votes, tip) => target % 2 == 0 ? votes.Select(v => (v, tip + 2)) : votes.Take(0).Select(v => (v, 0L)), StillAcknowledged,
                delay: _ => FinalityVoteService.TargetEpochAt(Globals.LastBlock.Height) % 2 == 0 ? 0 : 5, seconds: h => InHalf(h, 0, t => t % 2 == 1) ? 1 : 10);
            Assert.All(ElectedAtTheTip(Outside).Refusals, r => Assert.Equal("rule 3: the committee is reachable", r));
            var next = RealBlock(Office);
            Assert.True((await VreeService.AnswerProbeAsync(ProbeOf(Office, next), null)).Ack);
            Assert.All(ElectedAtTheTip(Outside).Refusals, r => Assert.StartsWith("rule 2", r));

            Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
            var hold = new CasterMembershipRecord
            {
                RecordSeq = 1, EffectiveFromHeight = Globals.LastBlock.Height + 1, PrevRecordHash = CasterMembershipStore.GetCurrent()!.RecordHash,
                ChangeType = VreeElection.MaintenanceHoldChangeType, HoldSeconds = 3_600, Casters = CasterMembershipStore.GetCurrent()!.Casters,
            };
            hold.RecordHash = CasterMembershipStore.ComputeRecordHash(hold);
            TipMade(420);
            Assert.True(VreeElection.HoldActive(new[] { hold }, Globals.LastBlock.Height, Globals.LastBlock.Timestamp, TimeUtil.GetTime(), VreeElection.BlockAt));
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(1, hold);
            CasterMembershipStore.InvalidateCache();
            VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: false);
            var view = VreeService.CurrentView()!;
            Assert.False(VreeService.FactsFor(view, Outside[0].Address).HoldActive);
            Assert.Null(VreeElection.SignRefusal(view, 0, VreeService.FactsFor(view, Outside[0].Address)));
        }

        /// <summary>
        /// The committee that was elected certified the block after the end. That is evidence against another election there, also while the ended
        /// committee shows its own block to everyone, before and after.
        /// </summary>
        [Fact]
        public async Task TheElectedCommitteesBlock_IsEvidence_AndTheEndedOnesDoesNotHideIt()
        {
            await OrderStands(781);
            var (elected, _) = ElectedAtTheTip(Outside);
            var theirs = RealBlock(Office, made: TimeUtil.GetTime() - 60);
            var first = RealBlock(MembersOf(elected!), elected);
            var (http, tip) = (VreeService.HttpGet, Globals.LastBlock);
            var view = VreeService.CurrentView()!;
            VreeService.HttpGet = (ip, _) => Task.FromResult<string?>(JsonConvert.SerializeObject(ip == "a" ? theirs : first));
            NetworkStallSurvey.Reply Claims(string ip, Block block) => new() { Ip = ip, Height = block.Height, TipHash = block.Hash };
            try
            {
                await VreeService.VerifyClaimsAsync(view, new[] { Claims("a", theirs) });
                Assert.False(VreeService.HasEvidenceAgainst(tip.Height, tip.Hash));
                await VreeService.VerifyClaimsAsync(view, new[] { Claims("a", theirs), Claims("b", first) });
                Assert.True(VreeService.HasEvidenceAgainst(tip.Height, tip.Hash));
                await VreeService.AnswerProbeAsync(ProbeOf(Office, theirs), null);
                Assert.True(VreeService.HasEvidenceAgainst(tip.Height, tip.Hash));

                // The same by a probe of the one elected.
                VreeService.ResetEvidenceForTests();
                DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(elected!.RecordSeq, elected);
                CasterMembershipStore.InvalidateCache();
                await VreeService.AnswerProbeAsync(ProbeOf(MembersOf(elected), first), null);
                Assert.True(VreeService.HasEvidenceAgainst(tip.Height, tip.Hash));
            }
            finally { VreeService.HttpGet = http; }
        }

        /// <summary>
        /// The committee stopped short of the end for the electors, who elected another at 780, and went on for this node. The order takes it back only to the end,
        /// and no block there carries an election: a seat says where one was carried, and this node takes that branch.
        /// </summary>
        [Fact]
        public async Task ANodeOnTheOldBranch_TakesTheElectionThatCameBeforeTheEnd()
        {
            await OrderStands(780, snapshots: true);
            var (elected, _) = ElectedAtTheTip(Outside);
            var first = RealBlock(MembersOf(elected!), elected);
            for (var h = 781; h <= 790; h++) { await Apply(h); Snapshots(h); }
            (Globals.ValidatorAddress, VreeService.LocalKey) = ("", () => ("", null, ""));
            await TermEndService.AtTheEndAsync();
            Assert.Equal((781, Hex(781), true), (Globals.LastBlock.Height, Globals.LastBlock.Hash, TermEnd.Waiting));
            _seconds += TermEndService.PullSeconds;
            var asked = await WithSeats(async _ => await TermEndService.TickAsync(), Elected(first));
            Assert.Equal(new[] { "6 GetTermEnd/610", "6 GetElectionAbove/750", "6 GetBlock/781" }, asked);
            Assert.Equal((781, first.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.Equal(elected!.RecordHash, MembershipChain.RecordFor(782)?.RecordHash);
            Assert.Empty(TermEnd.Unanswered());
            await WithSeats(async client =>
            {
                async Task<string> Asks(string height) => await client.GetStringAsync($"http://{AddressOf(6)}:{Globals.ValAPIPort}/valapi/validator/GetElectionAbove/{height}");
                Assert.Equal(("781", "0", "0"), (await Asks("750"), await Asks("781"), await Asks(long.MaxValue.ToString())));
            });
        }

        /// <summary>
        /// The committee certified two branches before the end, and the electors elected on the one this node does not hold. A seat has the
        /// election: this node goes over to its branch from the last common block on and takes the election there, whether it waits at the end,
        /// has gone on past it, or is not there yet. An election too few signed, or a branch that does not hold together, moves nothing.
        /// </summary>
        [Theory]
        [InlineData(781)]
        [InlineData(785)]
        [InlineData(780)]
        public async Task ANodeOnAnotherBranchThanTheElectors_GoesOverToTheirs(long tip)
        {
            var (theirs, mine, elected) = await TwoBranches(tip);
            if (tip > 781)
            {
                Assert.True(TermEnd.StillWaits());
                _seconds += TermEnd.WaitsSeconds;
                Assert.False(TermEnd.StillWaits());
                for (var h = 782; h <= tip; h++) { await Apply(h); Snapshots(h); }
            }

            async Task<List<string>> Pulls(Func<long, Block> serves)
            {
                _seconds += TermEndService.PullSeconds;
                return (await WithSeats(async _ => await TermEndService.PullAsync(), (_, path, _) => path.StartsWith("GetElectionAbove/") ? "782"
                    : path.StartsWith("GetBlock/") && long.Parse(path[9..]) is >= 779 and <= 782 and var h ? JsonConvert.SerializeObject(serves(h)) : "0")).Where(a => a.Contains("GetBlock/")).ToList();
            }
            var before = Globals.LastBlock.Hash;
            var few = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(theirs[782]))!;
            few.MembershipRecord!.Signatures[3] = few.MembershipRecord.Signatures[2];
            Assert.Equal(new[] { "6 GetBlock/782" }, await Pulls(h => h == 782 ? few : theirs[h]));
            Assert.Equal(new[] { "6 GetBlock/782", "6 GetBlock/781", "6 GetBlock/780" }, await Pulls(h => h == 780 ? mine[780] : theirs[h]));
            await WithSeats(async _ => Assert.False(await TermEndService.TakeElectedAsync(new TermEndOrder { Checkpoint = 780, EndsAt = 782 }, theirs[782], AddressOf(6))),
                (_, path, _) => JsonConvert.SerializeObject(theirs[long.Parse(path[9..])]));                                                                // no common block above the checkpoint
            Assert.Equal((tip, before), (Globals.LastBlock.Height, Globals.LastBlock.Hash));

            await Pulls(h => theirs[h]);
            Assert.Equal((782, theirs[782].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            for (var h = 779L; h <= 781; h++) Assert.Equal(theirs[h].Hash, BlockchainData.GetBlockHashByHeight(h));
            Assert.Equal(782, StateData.StateAppliedThrough);
            Assert.Equal(elected.RecordHash, MembershipChain.RecordFor(783)?.RecordHash);
            Assert.Empty(TermEnd.Unanswered());
            Assert.False(RecoverySourcePolicy.IsActive);
        }

        /// <summary>
        /// The committee took members out on one of its branches alone, this node's or the electors': other seats are electors there, and
        /// another number of signatures ratifies. This node goes over all the same, and drops the record of the branch it leaves.
        /// </summary>
        [Theory]
        [InlineData(1, 0)]
        [InlineData(2, 0)]
        [InlineData(0, 2)]
        [InlineData(1, 2)]
        public async Task ACommitteeThatChangedOnOneBranchAlone_KeepsNobodyFromGoingOver(int outOnMine, int outOnTheirs)
        {
            var (theirs, _, elected) = await TwoBranches(781, outOnMine, outOnTheirs);
            Assert.Equal((5 - outOnMine, outOnTheirs == 2 ? 5 : 4), (MembershipChain.RecordFor(782)!.Casters.Count, elected.Signatures.Count));
            await PullFrom(theirs);
            Assert.Equal((782, theirs[782].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.Equal(elected.RecordHash, MembershipChain.RecordFor(783)?.RecordHash);
            Assert.Equal(elected.RecordHash, CasterMembershipStore.GetCurrent()?.RecordHash);
            Assert.Empty(TermEnd.Unanswered());
        }

        /// <summary>
        /// Four seats signed the election where five ratify, which only the electors' branch says. This node goes over and does not take it.
        /// Back on its own branch neither the same election nor one for another block of that branch takes it back again before electors
        /// had the time to elect, and the ratified one does after that.
        /// </summary>
        [Theory]
        [InlineData(782, 782)]
        [InlineData(782, 781)]
        [InlineData(781, 782)]
        public async Task AnElectionThatDoesNotHold_TakesANodeBackOnce(long first, long second)
        {
            var (theirs, mine, _) = await TwoBranches(781, 0, 2);
            Dictionary<long, Block> Few(long height) => new(theirs) { [height] = ElectedByFew(theirs[height], theirs[782].MembershipRecord!) };

            await PullFrom(Few(first), first);
            Assert.Equal((first - 1, theirs[first - 1].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));

            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(778));
            for (var h = 779L; h <= 781; h++) Assert.True((await Takes(mine[h])).Taken);
            var times = StateData.TimesTakenBack;
            _seconds += TermEndService.BackAgainSeconds - 2 * TermEndService.PullSeconds;
            await PullFrom(Few(second), second);
            Assert.Equal((781, mine[781].Hash, times), (Globals.LastBlock.Height, Globals.LastBlock.Hash, StateData.TimesTakenBack));

            await PullFrom(theirs);
            Assert.Equal((782, theirs[782].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>The block with an election for its height that four seats signed.</summary>
        private Block ElectedByFew(Block block, CasterMembershipRecord like)
        {
            var few = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(block))!;
            var record = few.MembershipRecord = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(like))!;
            (record.EffectiveFromHeight, record.EpochHash) = (few.Height, few.PrevHash);
            record.RecordHash = CasterMembershipStore.ComputeRecordHash(record);
            var payload = CasterMembershipStore.CanonicalPayload(record);
            record.Signatures = Outside.Take(4).Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(payload, s.Key, s.Pub) }).ToList();
            return few;
        }

        /// <summary>
        /// A third branch parts from this node's one block further up, and has an election that does not hold either. Shown right after the first, it
        /// does not take this node back. A seat that serves a block nobody certified takes it nowhere, and does not hold the next seat up.
        /// </summary>
        [Fact]
        public async Task ABranchThatPartsFurtherUp_DoesNotTakeANodeBackRightAfterAnother()
        {
            var (theirs, mine, _) = await TwoBranches(781, 0, 2);
            async Task OnMine(long to)
            {
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(778));
                for (var h = 779L; h <= to; h++) Assert.True((await Takes(mine[h])).Taken);
            }
            await OnMine(779);
            var third = new Dictionary<long, Block> { [779] = mine[779] };
            for (var h = 780L; h <= 781; h++)
            {
                third[h] = RealBlock(Office, made: mine[h].Timestamp + 1);
                Assert.True((await Takes(third[h])).Taken);
            }
            third[781] = ElectedByFew(third[781], theirs[782].MembershipRecord!);
            await OnMine(781);

            var bare = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(theirs[779]))!;
            bare.ConsensusCertificate = null;
            await PullFrom(new Dictionary<long, Block>(theirs) { [779] = bare, [782] = ElectedByFew(theirs[782], theirs[782].MembershipRecord!) });
            Assert.Equal((781, mine[781].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            await PullFrom(new Dictionary<long, Block>(theirs) { [782] = ElectedByFew(theirs[782], theirs[782].MembershipRecord!) });
            Assert.Equal((781, theirs[781].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));

            await OnMine(781);
            await PullFrom(third, 781);
            Assert.Equal((781, mine[781].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            _seconds += TermEndService.BackAgainSeconds;
            await PullFrom(third, 781);
            Assert.Equal((780, third[780].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>
        /// The first seat takes this node over to the elected branch and stops after one block, and the committee gives it another one there. The next
        /// seat takes it on to the election at once, from the block that is not the electors'.
        /// </summary>
        [Fact]
        public async Task ANodeLeftHalfWayUpTheElectedBranch_IsTakenOnByTheNextSeat()
        {
            var (theirs, _, _) = await TwoBranches(781);
            var asked = 0;
            _seconds += TermEndService.PullSeconds;
            await WithSeats(async _ => Assert.False(await TermEndService.TakeElectedAsync(TermEnd.Unanswered()[0], theirs[782], AddressOf(6))),
                (_, path, _) => path == "GetBlock/780" && asked++ > 0 ? "0" : path.StartsWith("GetBlock/") ? JsonConvert.SerializeObject(theirs[long.Parse(path[9..])]) : "0");
            Assert.Equal((779, theirs[779].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            var other = RealBlock(Office, made: theirs[780].Timestamp + 1);
            Assert.NotEqual(theirs[780].Hash, other.Hash);
            Assert.True((await Takes(other)).Taken);

            await PullFrom(theirs);
            Assert.Equal((782, theirs[782].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>
        /// The seat that takes this node over needs a while for each block, or gives it another one at each height. It is the only one this node takes
        /// blocks from meanwhile, so it is left after two minutes, and the next seat goes on from the height reached. What one seat leaves of the
        /// ten minutes in which no other election takes the node back is time enough to elect, also after the way down.
        /// </summary>
        [Fact]
        public async Task ASeatThatIsSlowOnTheWayUp_IsLeftAfterTwoMinutes()
        {
            Assert.True(60 + TermEndService.HeldSeconds + VreeElection.ElectSeconds < TermEndService.BackAgainSeconds);
            var (theirs, _, _) = await TwoBranches(781);
            var up = 0;
            await WithSeats(async _ => Assert.False(await TermEndService.TakeElectedAsync(TermEnd.Unanswered()[0], theirs[782], AddressOf(6))), (_, path, _) =>
            {
                if (path is "GetBlock/779" or "GetBlock/780" && ++up > 2) _seconds += TermEndService.HeldSeconds / 2; // the first two are on the way down
                return path.StartsWith("GetBlock/") ? JsonConvert.SerializeObject(theirs[long.Parse(path[9..])]) : "0";
            });
            Assert.Equal(4, up);
            Assert.Equal((780, theirs[780].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.False(RecoverySourcePolicy.IsActive);

            await PullFrom(theirs);
            Assert.Equal((782, theirs[782].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>Each block on the way up is asked for by itself. A download from the seat on top would go on for as long as it gives a block now and then.</summary>
        [Fact]
        public async Task OnTheWayUp_NoDownloadIsWaitedFor()
        {
            var (theirs, _, _) = await TwoBranches(781);
            await Globals.BlocksDownloadSlim.WaitAsync(); // held by the downloader while it runs
            var pull = PullFrom(theirs);
            try { Assert.Same(pull, await Task.WhenAny(pull, Task.Delay(TimeSpan.FromSeconds(60)))); }
            finally { Globals.BlocksDownloadSlim.Release(); await pull; }
            Assert.Equal((782, theirs[782].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>
        /// A node that gave the order up takes the elected block in place of its own, and the blocks above it from the seat that served it. That seat says it
        /// has more and gives none: this node's other sources are back when its time is up, not when the download gives up by itself.
        /// </summary>
        [Fact]
        public async Task AfterTheElectedBlock_OneSeatIsTheOnlySourceForALimitedTime()
        {
            await NetworkThatEndsTerms();
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther), Snapshots, due: due);
            Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
            await RunCommittee(781, _ => _seats, Dishonest(Carrying.EveryOther), Snapshots, due: due);
            var (elected, _) = ElectedAtTheTip(Outside);
            var made = TimeUtil.GetTime();
            var first = RealBlock(_seats.Where(s => elected!.Casters.Any(c => c.Address == s.Address)).ToList(), elected, made);
            var went = RealBlock(Office, made: made - 1);
            await TermEndService.AtTheEndAsync();
            _seconds += TermEnd.WaitsSeconds;
            Assert.True((await Takes(went)).Taken);

            var seat = new NodeInfo { NodeIP = AddressOf(6), NodeHeight = 900 };
            Assert.True(Globals.Nodes.TryAdd(seat.NodeIP, seat));
            P2PClient.UpdateMaxHeight(900);
            var held = TermEndService.HeldSeconds;
            TermEndService.HeldSeconds = 1;
            try
            {
                _seconds += TermEndService.PullSeconds;
                var pull = WithSeats(async _ => await TermEndService.PullAsync(), Elected(first));
                var inTime = await Task.WhenAny(pull, Task.Delay(TimeSpan.FromSeconds(60))) == pull;
                await pull;
                Assert.True(inTime);
                Assert.Equal((782, first.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
                Assert.False(RecoverySourcePolicy.IsActive);
            }
            finally
            {
                TermEndService.HeldSeconds = held;
                Globals.Nodes.TryRemove(seat.NodeIP, out _);
                P2PClient.UpdateMaxHeight(-1);
            }
        }

        /// <summary>A node goes back twice for one election that does not hold, the second time further up and late: the wait for the ratified one counts from the first time.</summary>
        [Fact]
        public async Task GoingFurtherUpABranch_DoesNotPutTheNextOneOff()
        {
            var (theirs, mine, _) = await TwoBranches(781, 0, 2);
            var few = new Dictionary<long, Block>(theirs) { [782] = ElectedByFew(theirs[782], theirs[782].MembershipRecord!) };
            var asked = 0;
            await WithSeats(async _ => Assert.False(await TermEndService.TakeElectedAsync(TermEnd.Unanswered()[0], few[782], AddressOf(6))),
                (_, path, _) => path == "GetBlock/780" && asked++ > 0 ? "0" : path.StartsWith("GetBlock/") ? JsonConvert.SerializeObject(few[long.Parse(path[9..])]) : "0");
            Assert.True((await Takes(RealBlock(Office, made: theirs[780].Timestamp + 1))).Taken);

            _seconds += TermEndService.BackAgainSeconds - 2 * TermEndService.PullSeconds;
            await PullFrom(few);
            Assert.Equal((781, theirs[781].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));

            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(778));
            for (var h = 779L; h <= 781; h++) Assert.True((await Takes(mine[h])).Taken);
            await PullFrom(theirs);
            Assert.Equal((782, theirs[782].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>What is asked before a node goes over: distinct seats' own signatures, of a third of the seats and four at least. A signer that is no seat here is not counted.</summary>
        [Fact]
        public async Task BeforeANodeGoesOver_EnoughSeatsMustHaveSigned()
        {
            var (theirs, _, _) = await TwoBranches(781);
            bool Signed(Action<List<RecordSignature>> change)
            {
                var block = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(theirs[782]))!;
                change(block.MembershipRecord!.Signatures);
                return VreeElection.SignedForItsParent(block, 750);
            }
            RecordSignature Stranger(int i) => new() { SignerAddress = "xStranger" + i, Signature = "x" };
            Assert.True(Signed(_ => { }));
            Assert.True(Signed(s => s.Insert(0, Stranger(0))));
            Assert.False(Signed(s => s[3] = Stranger(0)));
            Assert.False(Signed(s => s[3] = s[2]));
            Assert.False(Signed(s => s.Add(s[2])));
            Assert.False(Signed(s => s[3].Signature = s[2].Signature));
            Assert.False(Signed(s => s.AddRange(Enumerable.Range(0, 7).Select(Stranger))));              // more than there are seats
            Assert.False(VreeElection.SignedForItsParent(theirs[781], 750));

            // A seat slashed by a block both branches have is no elector on either.
            var burns = Globals.SlashBurnHeight;
            try
            {
                Globals.SlashBurnHeight = Start;
                var bond = ValidatorBond.Row(theirs[782].MembershipRecord!.Signatures[3].SignerAddress)!;
                foreach (var (at, counts) in new[] { (751L, true), (750L, false) })
                {
                    bond.SlashedAtHeight = at;
                    DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(bond);
                    Assert.Equal(counts, Signed(_ => { }));
                }
            }
            finally { Globals.SlashBurnHeight = burns; }
        }

        /// <summary>
        /// Two electors slashed on the electors' branch alone leave five there in a network of twelve seats, and four ratify. A node that does not
        /// know of the slashes asks for no more than that, in a larger network for a third of its seats, or less where fewer can ratify.
        /// </summary>
        [Theory]
        [InlineData(12, 4, true)]
        [InlineData(13, 4, true)]
        [InlineData(14, 4, true)]
        [InlineData(15, 4, false)]
        [InlineData(15, 5, true)]
        [InlineData(16, 4, false)]
        [InlineData(16, 5, true)]
        [InlineData(17, 5, false)]
        [InlineData(18, 5, false)]
        public async Task ANodeAsksForNoMoreSignatures_ThanRatifyWhereSeatsWereSlashed(int seats, int signed, bool enough)
        {
            var (theirs, _, _) = await TwoBranches(781, 0, 2);
            var set = ValidatorSeats.SetInForceAt(750)!;
            set.Members = set.Members.Concat(Enumerable.Range(0, seats - set.Members.Count).Select(i => "xOther" + i)).OrderBy(a => a, StringComparer.Ordinal).ToList();
            DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(set);
            var signatures = theirs[782].MembershipRecord!.Signatures;
            Assert.Equal(5, signatures.Count);
            signatures.RemoveRange(signed, 5 - signed);
            if (seats == 12) Assert.Equal(signed, VreeElection.RatifyNeed(seats - 5 - 2));
            Assert.Equal(enough, VreeElection.SignedForItsParent(theirs[782], 750));
        }

        /// <summary>
        /// However many of the dishonest seats are slashed on the electors' branch alone, one of them left on the committee: what ratifies there
        /// is enough for a node on the other branch to go over. The dishonest seats alone are not, but for four of the smallest networks.
        /// </summary>
        [Fact]
        public void WhatRatifiesOnTheElectorsBranch_IsEnoughToGoOver_InANetworkOfAnySize()
        {
            for (var seats = 9; seats <= 512; seats++)
            {
                var dishonest = (seats - 1) / 3; // the most that are fewer than a third
                var needed = VreeElection.NeededBelow(seats);
                for (var slashed = 0; slashed < dishonest; slashed++)
                    Assert.True(needed <= VreeElection.RatifyNeed(seats - 5 - slashed), $"{seats} seats, {slashed} slashed");
                Assert.True(seats is 13 or 14 or 16 or 19 ? needed == dishonest : needed > dishonest, $"{seats} seats");
            }
        }

        /// <summary>A pull with every seat on <paramref name="branch"/>, its election at <paramref name="elected"/>.</summary>
        private async Task PullFrom(Dictionary<long, Block> branch, long elected = 782)
        {
            _seconds += TermEndService.PullSeconds;
            await WithSeats(async _ => await TermEndService.PullAsync(), (_, path, _) => path.StartsWith("GetElectionAbove/") ? elected.ToString()
                : path.StartsWith("GetBlock/") && branch.TryGetValue(long.Parse(path[9..]), out var block) ? JsonConvert.SerializeObject(block) : "0");
        }

        /// <summary>The block with a record of its committee, that takes the last <paramref name="count"/> members out, signed by the first three.</summary>
        private Block TakesOut(Block block, int count)
        {
            var office = MembershipChain.RecordFor(block.Height)!;
            var stay = Office.Take(5 - count).Select(s => s.Address).ToList();
            var record = new CasterMembershipRecord
            {
                RecordSeq = office.RecordSeq + 1, EffectiveFromHeight = block.Height, PrevRecordHash = office.RecordHash, ChangeType = "Demotion", ChangedAddress = Office[4].Address,
                Casters = office.Casters.Where(c => stay.Contains(c.Address)).ToList(),
            };
            record.RecordHash = CasterMembershipStore.ComputeRecordHash(record);
            var payload = CasterMembershipStore.CanonicalPayload(record);
            record.Signatures = Office.Take(3).Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(payload, s.Key, s.Pub) }).ToList();
            block.MembershipRun = new List<CasterMembershipRecord> { record };
            block.Hash = block.GetBlockHash();
            var producer = _seats[9];
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, producer.Key, producer.Pub);
            block.ConsensusCertificate = Certificate(block, Office);
            return block;
        }

        /// <summary>
        /// The committee's two branches from 779 on: the electors' with their election at 782, and the one this node, a wallet, is on up to
        /// <paramref name="tip"/> or the end. The committee takes the last members out at 779 on either: <paramref name="outOnMine"/>, <paramref name="outOnTheirs"/>.
        /// </summary>
        private async Task<(Dictionary<long, Block> Theirs, Dictionary<long, Block> Mine, CasterMembershipRecord Elected)> TwoBranches(long tip, int outOnMine = 0, int outOnTheirs = 0)
        {
            Globals.MembershipUncarriedReplaceHeight = Start;                                       // no later than the rule, on any network
            await OrderStands(778, snapshots: true);
            (Globals.ValidatorAddress, VreeService.LocalKey) = ("", () => ("", null, ""));
            TipMade(900);
            var now = TimeUtil.GetTime();
            async Task<Dictionary<long, Block>> Branch(long to, long later, int takenOut)
            {
                var blocks = new Dictionary<long, Block>();
                for (var h = 779L; h <= to; h++)
                {
                    // Certified by the last three, those the other branch may have taken out too, unless they are out here.
                    blocks[h] = RealBlock(takenOut > 0 ? Office : Office.Skip(2).ToList(), made: now - 800 + (h - 779) * 20 + later);
                    if (h == 779 && takenOut > 0) TakesOut(blocks[h], takenOut);
                    var (taken, step) = await Takes(blocks[h]);
                    Assert.True(taken, step);
                }
                return blocks;
            }
            var theirs = await Branch(781, 0, outOnTheirs);
            var (elected, refusals) = ElectedAtTheTip(Outside);
            Assert.True(elected != null, string.Join(" | ", refusals));
            theirs[782] = RealBlock(MembersOf(elected!), elected);
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(778));
            Assert.Equal((778, Hex(778)), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            var mine = await Branch(Math.Min(tip, 781), 5, outOnMine);
            Assert.NotEqual(theirs[779].Hash, mine[779].Hash);
            return (theirs, mine, elected!);
        }

        /// <summary>Whoever sends junk in a seat's name makes this node work out no electors: every signature is looked at before.</summary>
        [Fact]
        public async Task AnOrderWithOneGoodSignature_CostsNoElectors()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther));
            var known = typeof(TermEnd).GetField("_electors", BindingFlags.NonPublic | BindingFlags.Static)!;
            TermEnd.ResetForTests();
            var none = known.GetValue(null);
            foreach (var checkpoint in new[] { 750L, 740, 730, 720, 710, 700 })
            {
                var order = Order(checkpoint, Outside.Take(4));
                order.Signatures[3].Signature = order.Signatures[2].Signature;
                Assert.Equal("a signature does not verify", TermEndService.Take(order));
            }
            Assert.Same(none, known.GetValue(null));
            Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
            Assert.NotSame(none, known.GetValue(null));
        }

        // ── Nodes that could not go back, or were left alone ────────────────────────────────────────────────

        /// <summary>
        /// A node that caught up through the standstill takes no snapshots while it does, and the last final block can come just after the
        /// slot's turn. It still has one to go back by to the end of the term. Nothing is taken before the rule's height.
        /// </summary>
        [Theory]
        [InlineData(700, 760, true)]
        [InlineData(0, 750, true)]
        [InlineData(long.MaxValue, 760, true)]
        [InlineData(0, 750, false)]
        public async Task ANodeThatCaughtUp_CanGoBackToTheEnd(long syncedUpTo, long checkpoint, bool ruled)
        {
            await NetworkThatEndsTerms(ruled ? Start : 2_000);
            (Globals.ValidatorAddress, VreeService.LocalKey) = ("", () => ("", null, ""));
            void Slots(long tip) { if (tip <= syncedUpTo || StateSnapshotService.DueForATermsEnd(tip)) Snapshots(tip); }
            var due = new List<(FinalityVotePool.Received Vote, long At)>();
            if (checkpoint == 760) await RunCommittee(Opens(71) + 5, _ => _seats, Honest, Slots, due: due);
            var end = TermEnd.EndsAtFor(checkpoint);
            await RunCommittee(end + 48, _ => _seats, Dishonest(Carrying.EveryOther), Slots, due: due);
            var final = Finality.FinalThrough()!.Value;
            var slot = SnapshotManifest.GetManifest()?.FindById(SnapshotManifest.AnchorSlot100);
            if (!ruled) { Assert.True(slot == null || slot.Height == 0); return; }
            Assert.Equal((final + 40, SnapshotSlotStatus.Valid), (slot!.Height, slot.Status));
            Assert.Null(TermEndService.Take(Order(checkpoint, Outside.Take(4))));
            await TermEndService.AtTheEndAsync();
            Assert.Equal((end - 1, Hex(end - 1)), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>
        /// The reserved snapshot is not usable when finality stops, and its copy in the background is whole only after the end of the term, or after
        /// the block the committee's branches part at. An earlier one stays while finality stands still, and takes the node back to either: also when
        /// finality moved on by a checkpoint (<paramref name="movesOn"/>) after the electors signed. The reserved one is taken in time where it needs no copy (0).
        /// </summary>
        [Theory]
        [InlineData(0, true, false)]
        [InlineData(660, true, false)]
        [InlineData(660, true, true)]
        [InlineData(680, true, false)]
        [InlineData(800, true, false)]
        [InlineData(800, false, false)]
        public async Task ANodeWhoseSnapshotIsCopiedForLong_CanGoBackToTheEnd(long wholeAt, bool allFineOnes, bool movesOn)
        {
            using var release = new ManualResetEventSlim();
            StateSnapshotService.ForgetRebuildForTests();
            StateSnapshotService.BackgroundCopyDoneForTests = _ => release.Wait(TimeSpan.FromSeconds(60));
            try
            {
                await NetworkThatEndsTerms();
                (Globals.ValidatorAddress, VreeService.LocalKey) = ("", () => ("", null, ""));
                Plan plan = (target, votes, tip) => movesOn && target == 63 ? votes.Select(v => (v, 675L)) : Dishonest(Carrying.EveryOther)(target, votes, tip);
                await RunCommittee(840, _ => _seats, plan, tip =>
                {
                    if (tip == 674) Assert.Equal(610, Finality.FinalThrough());
                    if (tip < 650)
                    {
                        Snapshots(tip);
                        if (tip == 645 || (allFineOnes && tip == 648)) StateSnapshotService.UpdateCycleAsync(tip, Globals.LastBlock.Hash).GetAwaiter().GetResult();
                        return;
                    }
                    if (tip == 650) Assert.Equal(allFineOnes, StateSnapshotService.GetSlots().Take(SnapshotManifest.SlotCount).All(s => s.Status == SnapshotSlotStatus.Valid));
                    if (tip % StateSnapshotService.SnapshotCadence != 0) return;
                    StateTreiStatusService.SetSynced(tip);
                    if (tip == 650 && wholeAt > 0) SnapshotManifest.GetManifest()!.Upsert(new SnapshotManifest { SlotId = SnapshotManifest.AnchorSlot100, Status = SnapshotSlotStatus.Invalid });
                    if (tip == wholeAt)
                    {
                        release.Set();
                        Assert.True(StateSnapshotService.RebuildCopy!.Wait(TimeSpan.FromSeconds(30)));
                    }
                    (tip % SnapshotManifest.AnchorCadence100 == 0 || StateSnapshotService.DueForATermsEnd(tip) ? StateSnapshotService.UpdateAnchorCycleAsync(tip, Globals.LastBlock.Hash, SnapshotManifest.AnchorSlot100, rebuildInBackground: wholeAt > 0)
                        : StateSnapshotService.UpdateCycleAsync(tip, Globals.LastBlock.Hash, rebuildInBackground: true)).GetAwaiter().GetResult();
                });
                Assert.Equal(movesOn ? 620 : 610, Finality.FinalThrough());
                var slots = StateSnapshotService.GetSlots();
                Assert.Equal(1, slots.Count(s => s.SlotId <= SnapshotManifest.SlotCount && s.Height < 782));
                Assert.Equal(wholeAt switch { 0 => 650, 800 => 810, _ => wholeAt }, slots.Single(s => s.SlotId == SnapshotManifest.AnchorSlot100).Height); // at 800 its own turn comes up, too
                Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
                await TermEndService.AtTheEndAsync();
                Assert.Equal((781, Hex(781)), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
                // The first checkpoint an order can name is 650: the electors may be on a branch that parts at 651.
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(650));
                Assert.Equal((650, Hex(650)), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            }
            finally
            {
                release.Set();
                StateSnapshotService.StopRebuild();
                StateSnapshotService.BackgroundCopyDoneForTests = null;
                StateSnapshotService.ForgetRebuildForTests();
            }
        }

        /// <summary>The network with fifty blocks a checkpoint, seen by a wallet: 650 is final, and the chain is five blocks on.</summary>
        private async Task FiftyBlocksACheckpoint()
        {
            await NetworkThatEndsTerms();
            (Globals.ValidatorAddress, VreeService.LocalKey) = ("", () => ("", null, ""));
            Globals.FinalityEpochBlocks = 50;
            Checkpoints.DeleteAll();
            await Blocks(655);
            Final(13);
        }

        private static LiteDB.ILiteCollection<FinalityCheckpointRow> Checkpoints => DbContext.DB_BtcAttest.GetCollection<FinalityCheckpointRow>(Finality.CheckpointsCollection);

        private static void Final(long epoch) => Checkpoints.Upsert(new FinalityCheckpointRow { Epoch = epoch, Hash = Hex(FinalityVote.HeightOf(epoch)), Justified = true, Final = true });

        /// <summary>Blocks without votes. A node that catches up takes no snapshots but the one for the end of a term.</summary>
        private static async Task Blocks(long until, bool catchesUp = false)
        {
            while (Globals.LastBlock.Height < until)
            {
                await Apply(Globals.LastBlock.Height + 1);
                if (!catchesUp || StateSnapshotService.DueForATermsEnd(Globals.LastBlock.Height)) Snapshots(Globals.LastBlock.Height);
            }
        }

        /// <summary>
        /// An order by the checkpoint at 900 came to nothing, and finality stopped again at 950, before its end: it stands still. A node that catches up takes the
        /// snapshot for the next one all the same, at the first checkpoint that one can name.
        /// </summary>
        [Fact]
        public async Task ASecondOrderInATerm_FindsItsSnapshotToo()
        {
            await FiftyBlocksACheckpoint();
            long Reserved() => SnapshotManifest.GetManifest()!.FindById(SnapshotManifest.AnchorSlot100).Height;
            await Blocks(951, catchesUp: true);
            Assert.Equal(900, Reserved());
            Assert.Null(TermEndService.Take(Order(900, Outside.Take(4))));
            Final(19);
            await Blocks(1_300, catchesUp: true);
            Assert.Equal(900, Assert.Single(TermEnd.Unanswered()).Checkpoint);
            Assert.Equal(1_200, Reserved());
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(1_200));
        }

        /// <summary>
        /// With fifty blocks a checkpoint the last final one is 650 when the electors end the term at 1012, by the checkpoint at 900. Then the committee carries
        /// votes it held back, and finality moves on by as many checkpoints as <paramref name="by"/>. While the order stands the snapshots it needs stay: the electors
        /// may be on a branch that parts at 901.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(4)]
        [InlineData(5)]
        public async Task WhenFinalityMovesOnAfterTheOrder_TheNodeCanStillGoBack(long by)
        {
            await FiftyBlocksACheckpoint();
            await Blocks(951);
            Assert.Null(TermEndService.Take(Order(900, Outside.Take(4))));
            Final(13 + by);
            await Blocks(1_011);
            Assert.Equal((650 + 50 * by, 1_012L), (Finality.FinalThrough(), TermEnd.Standing()!.EndsAt));
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(900));
            Assert.Equal((900, Hex(900)), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>
        /// The first checkpoint an order can name is the lowest an elector still signs for at the first tip it can have a proof at, six checkpoints
        /// after the last final one: with ten blocks a checkpoint four of them after that one, with fifty five.
        /// </summary>
        [Theory]
        [InlineData(10, 4)]
        [InlineData(20, 4)]
        [InlineData(30, 5)]
        [InlineData(50, 5)]
        public void TheFirstCheckpointAnOrderCanName_IsTheLowestStillSignedFor(long blocks, long after)
        {
            Globals.FinalityEpochBlocks = blocks;
            Assert.Equal((61 + after) * blocks, TermEnd.FirstCheckpoint(61));
        }

        /// <summary>The block path takes that snapshot as the block is taken, on a node that is not synced yet; not one checkpoint earlier, and not again.</summary>
        [Theory]
        [InlineData(640, 0)]
        [InlineData(650, 650)]
        [InlineData(660, 650)]
        public async Task TheSnapshotForTheEnd_IsTakenWithTheBlock_WhileANodeCatchesUp(long height, long slot)
        {
            await NetworkThatEndsTerms();
            Globals.IsChainSynced = false;
            await RunCommittee(height - 1, _ => _seats.Take(5), Honest, tip => { if (tip == 650) Snapshots(tip); });
            Assert.Equal(610, Finality.FinalThrough());
            StateTreiStatusService.SetSynced(height - 1);
            var (taken, step) = await Takes(RealBlock(Office));
            Assert.True(taken, step);
            Assert.Equal(slot, SnapshotManifest.GetManifest()?.FindById(SnapshotManifest.AnchorSlot100) is { Status: SnapshotSlotStatus.Valid } s ? s.Height : 0);
        }

        /// <summary>
        /// On the elected branch two peers are far ahead on the ended committee's. The peers on this node's own branch are not dropped for being behind those,
        /// until a block at the end or above it is final; one that gives no height is.
        /// </summary>
        [Fact]
        public async Task PeersOnTheElectedBranch_AreNotBehind()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther));
            var heights = new long[] { 900, 900, 785, -1 };
            Assert.Equal(897, P2PClient.BehindBelow(heights));
            Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
            Assert.Equal(0, P2PClient.BehindBelow(heights));
            await RunCommittee(781, _ => _seats, Dishonest(Carrying.EveryOther));
            var (elected, _) = ElectedAtTheTip(Outside);
            Assert.True((await Takes(RealBlock(MembersOf(elected!), elected))).Taken);
            Assert.Null(TermEnd.Standing());
            Assert.Equal(0, P2PClient.BehindBelow(heights));
            await RunCommittee(Opens(83), _ => _seats, Honest);
            Assert.True(Finality.FinalThrough() >= 782);
            Assert.Equal(897, P2PClient.BehindBelow(heights));
            Assert.Equal(Globals.LastBlock.Height - 3, P2PClient.BehindBelow(new long[] { 10, 20 }));
        }

        /// <summary>
        /// A node that took a block past the end from the casters' hub goes back, and takes the block of the elected committee from the hub too: it had
        /// already accepted one at that height.
        /// </summary>
        [Fact]
        public async Task ABlockPushedAfterTheNodeWentBack_IsTaken()
        {
            var accepted = typeof(BlockcasterNode).GetField("_acceptedHeight", BindingFlags.NonPublic | BindingFlags.Static)!;
            var before = accepted.GetValue(null);
            try
            {
                accepted.SetValue(null, -1L);
                await NetworkThatEndsTerms();
                (Globals.ValidatorAddress, VreeService.LocalKey) = ("", () => ("", null, ""));
                await RunCommittee(781, _ => _seats, Dishonest(Carrying.EveryOther), Snapshots);
                await BlockcasterNode.ReceiveConfirmedBlock(JsonConvert.SerializeObject(RealBlock(Office)), AddressOf(0));
                Assert.Equal(782, Globals.LastBlock.Height);
                Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
                await TermEndService.AtTheEndAsync();
                Assert.Equal(781, Globals.LastBlock.Height);
                var (elected, _) = ElectedAtTheTip(Outside);
                var first = RealBlock(MembersOf(elected!), elected);
                await BlockcasterNode.ReceiveConfirmedBlock(JsonConvert.SerializeObject(first), AddressOf(6));
                Assert.Equal(first.Hash, Globals.LastBlock.Hash);
            }
            finally { accepted.SetValue(null, before); }
        }

        /// <summary>
        /// An honest member of the ended committee had agreed on another block at the end. It takes the elected one from a seat. So does
        /// a member of the elected committee that missed the round: otherwise a caster takes no block at the tip that it has not agreed on.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACaster_TakesTheElectedBlockFromASeat(bool elects)
        {
            await OrderStands(781);
            var (elected, _) = ElectedAtTheTip(Outside);
            var first = RealBlock(MembersOf(elected!), elected);
            var (caster, me) = (Globals.IsBlockCaster, elects ? MembersOf(elected!)[0] : _seats[0]);
            try
            {
                (Globals.ValidatorAddress, VreeService.LocalKey, Globals.IsBlockCaster) = (me.Address, () => (me.Address, me.Key, me.Pub), true);
                if (!elects) Globals.CasterApprovedBlockHashDict[782] = Hex(782);
                Assert.True(await TermEndService.TakeElectedAsync(TermEnd.Standing()!, first, AddressOf(6)));
                Assert.Equal(first.Hash, Globals.LastBlock.Hash);
                Assert.Equal(elects, Globals.IsBlockCaster);
            }
            finally
            {
                Globals.IsBlockCaster = caster;
                Globals.CasterApprovedBlockHashDict.TryRemove(782, out string? _);
            }
        }

        /// <summary>Another recovery has its sources set: the election is taken at a later turn, and those sources stay.</summary>
        [Fact]
        public async Task WhileAnotherRecoveryRuns_ItsSourcesStay()
        {
            await OrderStands(781, snapshots: true);
            var order = TermEnd.Standing()!;
            var (elected, _) = ElectedAtTheTip(Outside);
            var first = RealBlock(MembersOf(elected!), elected);
            for (var h = 782; h <= 785; h++) await Apply(h);
            using (RecoverySourcePolicy.Hold(new[] { OtherSource }, Array.Empty<string>()))
            {
                Assert.False(await TermEndService.TakeElectedAsync(order, first, AddressOf(6)));
                Assert.True(OthersStay());
            }
            Assert.True(await TermEndService.TakeElectedAsync(order, first, AddressOf(6)));
            Assert.False(RecoverySourcePolicy.IsActive);
        }

        private const string OtherSource = "198.51.100.7";
        private static bool OthersStay() => RecoverySourcePolicy.IsEligible(OtherSource) && !RecoverySourcePolicy.IsEligible(AddressOf(6)) && !RecoverySourcePolicy.IsEligible(AddressOf(0));

        /// <summary>
        /// Another recovery begins while a seat names the blocks of its branch, or while this node takes them. The other one keeps its sources
        /// until it ends, and this node goes over at a later turn or finishes what it began.
        /// </summary>
        [Fact]
        public async Task ARecoveryThatBeginsMeanwhile_KeepsItsSources()
        {
            var (theirs, mine, _) = await TwoBranches(781);
            var order = TermEnd.Standing()!;
            IDisposable? other = null;
            async Task<(bool Taken, List<string> Asked)> Takes(Action<long, int> asked)
            {
                var (taken, times) = (false, new Dictionary<long, int>());
                var paths = await WithSeats(async _ => taken = await TermEndService.TakeElectedAsync(order, theirs[782], AddressOf(6)), (_, path, _) =>
                {
                    if (!path.StartsWith("GetBlock/") || !theirs.TryGetValue(long.Parse(path[9..]), out var block)) return "0";
                    asked(block.Height, times[block.Height] = times.GetValueOrDefault(block.Height) + 1);
                    return JsonConvert.SerializeObject(block);
                });
                return (taken, paths.Where(p => p.Contains("GetBlock/")).ToList());
            }
            var named = new[] { "6 GetBlock/781", "6 GetBlock/780", "6 GetBlock/779" };

            var (went, seen) = await Takes((height, _) => { if (height == 779) other = RecoverySourcePolicy.Hold(new[] { OtherSource }, Array.Empty<string>()); });
            Assert.False(went);
            Assert.Equal(named, seen);
            Assert.True(OthersStay());
            other!.Dispose();
            Assert.False(RecoverySourcePolicy.IsActive);

            try
            {
                (went, seen) = await Takes((height, _) => { if (height == 779) ForkRecoveryUtility.SetRecoveryInProgressForTests(true); });   // its sources are not set yet
                Assert.False(went);
                Assert.Equal(named, seen);
            }
            finally { ForkRecoveryUtility.SetRecoveryInProgressForTests(false); }
            Assert.Equal((781, mine[781].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));

            (went, _) = await Takes((height, time) => { if (height == 780 && time == 2) other = RecoverySourcePolicy.Hold(new[] { OtherSource }, Array.Empty<string>(), replace: true); });
            Assert.True(went);
            Assert.Equal((782, theirs[782].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.True(OthersStay());
            other.Dispose();
            Assert.False(RecoverySourcePolicy.IsActive);
        }

        /// <summary>
        /// Fork detection finds the casters on another block while this node goes over to a branch: it leaves those sources in force and tries again later. With
        /// none in force it sets its own, and takes them back. So does the recovery that rolls the tip back.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ForkRecovery_TakesBackItsOwnSourcesOnly(bool held)
        {
            await NetworkThatEndsTerms();
            (Globals.ValidatorAddress, VreeService.LocalKey) = ("", () => ("", null, ""));
            await RunCommittee(650, _ => _seats, Honest, Snapshots);
            using var other = held ? RecoverySourcePolicy.Hold(new[] { OtherSource }, Array.Empty<string>()) : null;
            var (own, reference) = (0, -1);
            string Serves(int seat, string path, HttpContent? _)
            {
                if (!path.StartsWith("GetBlockHash/")) return "0";
                if (RecoverySourcePolicy.IsActive && RecoverySourcePolicy.IsEligible(AddressOf(0)) && !RecoverySourcePolicy.IsEligible(OtherSource)) own++;
                var height = long.Parse(path[13..]);
                if (height < 650 && seat != (reference < 0 ? reference = seat : reference)) return "0";          // one that names the common block is enough
                return JsonConvert.SerializeObject(new { Hash = height == 650 ? new string('f', 64) : Hex(height), Height = height });
            }
            try
            {
                await WithSeats(async _ => { for (var i = 0; i < 2; i++) await ForkDetectionService.CheckAsync("test"); }, Serves);
                Assert.Equal(held ? "another-recovery-running" : "remote-block-unavailable", ForkDetectionService.LastRecoveryResult);
                Assert.Equal(held, own == 0);
                Assert.Equal((held, held), (OthersStay(), RecoverySourcePolicy.IsActive));

                await WithSeats(async _ => await ForkRecoveryUtility.RecoverAsync(650, "DesyncReconcile", 1), held ? (_, _, _) => "0" : Serves); // without the casters on another block it sets none
                Assert.Equal(649, Globals.LastBlock.Height);
                Assert.Equal((held, held), (OthersStay(), RecoverySourcePolicy.IsActive));
            }
            finally { typeof(ForkDetectionService).GetMethod("MarkHealthy", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { 0L }); }
        }

        /// <summary>A node that starts at the end of the term, its peers ahead on the ended committee's branch: it counts as caught up, so it signs and asks. Without the order it goes on catching up.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANodeThatStartsAtTheEnd_IsCaughtUp(bool ordered)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(Opens(75), _ => _seats, Dishonest(Carrying.EveryOther));
            if (ordered) Assert.Null(TermEndService.Take(Order(750, Outside.Take(4))));
            await RunCommittee(781, _ => _seats, Dishonest(Carrying.EveryOther));
            var tip = Globals.LastBlock;
            await using var run = new StartupSyncCheckTests.SyncRun(781, 0, testNet: false, waitSeconds: 1);
            Globals.LastBlock = tip;
            await run.Set(900, 900, 900);
            run.Start();
            Assert.Equal(ordered, await run.Synced(TimeSpan.FromSeconds(ordered ? 30 : 4)));
        }
    }
}
