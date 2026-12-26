using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A committee that stops while its members go on answering: what it says and shows puts its replacement off for a limited time, and
    /// electors it left on different blocks come together on one.
    /// </summary>
    public partial class SeatRollCallTests
    {
        /// <summary>A certified block for the next height that differs from any other made for it.</summary>
        private Block Certified(long madeAgo) => RealBlock(Office, made: TimeUtil.GetTime() - madeAgo);

        /// <summary>
        /// The committee makes no more blocks. Its members answer as before, and show nothing, the certificate of a next block nobody is
        /// given, or a second block at the last height. The electors wait for it for ten minutes, and then replace it.
        /// </summary>
        [Theory]
        [InlineData("nothing")]
        [InlineData("a block nobody gets")]
        [InlineData("a second block")]
        public async Task ACommitteeThatStops_IsReplaced_WhateverItShows(string shows)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(700, _ => _seats, Honest);
            TipMade(900);
            var (first, second) = (Certified(850), Certified(845));
            var (at701, why701) = await Takes(first);
            Assert.True(at701, why701);
            var shown = shows == "a second block" ? second : shows == "nothing" ? null : Certified(840);
            async Task Shows() { if (shown != null) await VreeService.AnswerProbeAsync(ProbeOf(Office, shown), null); }

            await Shows();
            Assert.Null(TermEnd.Standing());
            var (early, refusals) = ElectedAtTheTip(Outside, stood: 590);
            Assert.Null(early);
            Assert.All(refusals, r => Assert.StartsWith(shows == "nothing" ? "rule 3" : "rule 2", r));

            await Shows();
            var (elected, none) = ElectedAtTheTip(Outside, stood: 610);
            Assert.True(elected != null, string.Join(" | ", none));
            var members = MembersOf(elected!);
            Assert.Empty(members.Intersect(Office));
            var (taken, step) = await Takes(RealBlock(members, elected));
            Assert.True(taken, step);
            Assert.Equal((702, elected!.RecordHash), (Globals.LastBlock.Height, CasterMembershipStore.GetCurrent()!.RecordHash));
        }

        /// <summary>
        /// A validator that is behind acknowledges the committee's tip while the block may still come, and no longer once it has waited for as
        /// long as it takes to elect. It signs five minutes later, so it is never counted on both sides.
        /// </summary>
        [Theory]
        [InlineData(280, true)]
        [InlineData(310, false)]
        [InlineData(900, false)]
        public async Task ATipWhoseBlockNeverComes_IsNoLongerAcknowledged(long stood, bool acknowledged)
        {
            await NetworkThatEndsTerms();
            await RunCommittee(700, _ => _seats, Honest);
            var next = Certified(10);
            TipMade(stood);
            var answer = await VreeService.AnswerProbeAsync(ProbeOf(Office, next), null);
            Assert.Equal((acknowledged, acknowledged ? "" : "no block came here for too long"), (answer.Ack, answer.Reason));
            Assert.True((await Probe(Office)).Ack);                                                // at its own tip it is as before
            if (stood < 600) return;

            var (elected, refusals) = ElectedAtTheTip(Outside, stood);
            Assert.True(elected != null, string.Join(" | ", refusals));
        }

        /// <summary>
        /// The committee moves a node from one block to the other at the same height, up and down, just before its election opens. The stall goes
        /// on: only a height the node was never at, or the first block of an elected committee, ends it.
        /// </summary>
        [Fact]
        public async Task AnotherBlockAtAHeightTheNodeWasAt_DoesNotEndTheStall()
        {
            await NetworkThatEndsTerms();
            await RunCommittee(700, _ => _seats, Honest, Snapshots);
            TipMade(900);
            var (a, b) = (Certified(850), Certified(845));
            Assert.True((await Takes(a)).Taken);
            Stands(290);
            Assert.InRange(VreeElection.StallSeconds(), 290, 295);

            foreach (var block in new[] { b, a, b })
            {
                await ForkCorrectionService.HandleForkCorrectionAsync(701, JsonConvert.SerializeObject(block), AddressOf(0));
                Assert.Equal((701, block.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
                Assert.InRange(TimeUtil.GetTime() - Globals.LastBlockAddedTimestamp, 0, 30);
                Assert.InRange(VreeElection.StallSeconds(), 290, 340);
            }
            Assert.True((await Takes(RealBlock(Office, made: TimeUtil.GetTime() - 5))).Taken);
            Assert.InRange(VreeElection.StallSeconds(), 0, 5);

            // Back below it, the first block of an elected committee ends the stall, and the next block of any other does not.
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(700));
            VreeElection.NoteReached(new Block { Height = 703, Hash = Hex(703) }, TimeUtil.GetTime() - 610);
            var record = new CasterMembershipRecord { ChangeType = VreeElection.EmergencyElectionChangeType, RecordHash = Hex(1) };
            Block At701(string hash, CasterMembershipRecord? r) => Globals.LastBlock = new Block { Height = 701, Hash = hash, Timestamp = TimeUtil.GetTime() - 700, MembershipRecord = r };
            void Taken(Block block) { Globals.LastBlockAddedTimestamp = TimeUtil.GetTime(); VreeElection.NoteReached(block, TimeUtil.GetTime()); }
            Taken(At701(Hex(1), null));
            Assert.InRange(VreeElection.StallSeconds(), 610, 640);
            Taken(At701(Hex(2), record));
            Assert.InRange(VreeElection.StallSeconds(), 0, 5);
            VreeElection.NoteReached(new Block { Height = 703, Hash = Hex(703) }, TimeUtil.GetTime() - 610);
            Taken(At701(Hex(3), record));                                                          // the same election in another block
            Assert.InRange(VreeElection.StallSeconds(), 610, 640);
        }

        // ── Electors on different blocks ────────────────────────────────────────────────────────────────────

        private sealed class ClientsOf : System.Net.Http.IHttpClientFactory
        {
            private readonly System.Net.Http.HttpMessageHandler _seats;
            public ClientsOf(System.Net.Http.HttpMessageHandler seats) => _seats = seats;
            public System.Net.Http.HttpClient CreateClient(string name) => new(_seats, disposeHandler: false);
        }

        private sealed record Shown(long Height, string Hash);

        /// <summary>A moment in a turn of the seat at this place: none of the <paramref name="after"/> has the turn before it.</summary>
        private void TurnOf(int seat, int second = 5, params int[] after)
        {
            var electors = _seats.Skip(5).Select(s => s.Address).ToList();
            var turn = Enumerable.Range(1, 100_000).First(t => ElectorTurns.OrderIn(t, electors) is var order && after.Append(seat).Select((s, i) => order[i] == _seats[s].Address).All(x => x));
            ElectorTurns.Now = () => turn * ElectorTurns.TurnSeconds + second;
        }

        /// <summary>
        /// This node's survey and then its turn of the loop. Each seat says it is at <paramref name="tips"/> by its place (at this node's tip
        /// otherwise) and serves <paramref name="blocks"/>. What was asked in the loop.
        /// </summary>
        private async Task<List<string>> SurveyAndTick(Dictionary<int, Shown> tips, IEnumerable<Block> blocks, bool survey = true, Func<int, bool>? casting = null)
        {
            var served = blocks.GroupBy(b => b.Hash).ToDictionary(g => g.Key, g => g.First());
            Block? At(int seat, long height)
            {
                var block = tips.TryGetValue(seat, out var shown) ? served.GetValueOrDefault(shown.Hash) : null;
                while (block != null && block.Height > height) block = served.GetValueOrDefault(block.PrevHash);
                return block?.Height == height ? block : null;
            }
            casting ??= seat => seat < 5;
            var asked = new List<string>();
            await WithSeats(async _ =>
            {
                Globals.HttpClientFactory = new ClientsOf(NodeHttp.PeerHandlerForTests!);
                VreeService.HttpGet = _priorVree.Item2;                                             // the node's own, over HTTP
                if (survey) await VreeService.RunSurveyAsync(VreeService.CurrentView()!);
                asked.Clear();
                await VreeService.TickAsync();
            }, (seat, path, _) =>
            {
                asked.Add($"{seat} {path}");
                if (path == "Health") return tips.TryGetValue(seat, out var t) ? JsonConvert.SerializeObject(new { t.Height, TipHash = t.Hash, Casting = casting(seat) })
                    : JsonConvert.SerializeObject(new { Globals.LastBlock.Height, TipHash = Globals.LastBlock.Hash, Casting = casting(seat) });
                if (path.StartsWith("GetBlock/")) return At(seat, long.Parse(path[9..])) is { } block ? JsonConvert.SerializeObject(block) : "0";
                if (path.StartsWith("GetBlockHash/") && tips.ContainsKey(seat)) return At(seat, long.Parse(path[13..])) is { } b ? JsonConvert.SerializeObject(new { b.Hash, b.Validator, b.Height, Committed = true }) : "0";
                return path.StartsWith("GetElectionSignature/") ? null : "0";
            });
            return asked;
        }

        /// <summary>
        /// This node holds the first of two blocks the committee certified at 701, and has stood there for <paramref name="stood"/> seconds.
        /// <paramref name="ordered"/>: at 781 instead, where the electors ended the committee's term.
        /// </summary>
        private async Task<(Block Mine, Block Theirs)> Split(long stood = 610, bool ordered = false)
        {
            if (ordered) await OrderStands(780, snapshots: true);
            else await NetworkThatEndsTerms();
            Globals.VreeRungReplaceHeight = Start;                                                 // rung 0 is collected for as long as its members answer
            if (!ordered) await RunCommittee(700, _ => _seats, Honest, Snapshots);
            TipMade(900);
            var (mine, theirs) = (Certified(850), Certified(845));
            Assert.True((await Takes(mine)).Taken);
            Stands(stood);
            return (mine, theirs);
        }

        private static void Stands(long seconds)
        {
            Globals.LastBlockAddedTimestamp = TimeUtil.GetTime() - seconds;
            VreeElection.ClearCachesForTests();
            VreeElection.NoteReached(Globals.LastBlock, TimeUtil.GetTime() - seconds);
        }

        /// <summary>
        /// Two of the five electors hold one block and three the other: neither elects, as four must sign. In the turn of one of the others this
        /// node goes over to theirs, the stall goes on, and there the electors elect. The same at the end of a term the electors ended.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ElectorsOnTwoBlocks_ComeTogether_AndElect(bool ordered)
        {
            var (mine, theirs) = await Split(ordered: ordered);
            var at = Globals.LastBlock.Height;
            Assert.Equal((ordered ? 781 : 701, ordered), (at, TermEnd.Waiting));
            var tips = new Dictionary<int, Shown> { [7] = new(at, theirs.Hash), [8] = new(at, theirs.Hash), [9] = new(at, theirs.Hash) };
            TurnOf(8);
            await SurveyAndTick(tips, new[] { theirs });
            Assert.Equal((at, theirs.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.Equal(at, StateData.StateAppliedThrough);
            Assert.InRange(VreeElection.StallSeconds(), 610, 700);
            Assert.False(RecoverySourcePolicy.IsActive);
            Assert.NotEqual(mine.Hash, theirs.Hash);

            // The seat that held this node's block has the same turn. All stand on one block now.
            await SurveyAndTick(new(), new[] { theirs });
            var record = CasterMembershipStore.GetCurrent()!;
            Assert.Equal((VreeElection.EmergencyElectionChangeType, theirs.Hash.ToLowerInvariant(), 4), (record.ChangeType, record.EpochHash.ToLowerInvariant(), record.Signatures.Count));
            var (taken, step) = await Takes(RealBlock(MembersOf(record), record));
            Assert.True(taken, step);
            Assert.InRange(VreeElection.StallSeconds(), 0, 5);
        }

        /// <summary>
        /// Who has the turn, and when a node goes over: to an elector that is not behind, in the first minute, once a turn. A block of the
        /// committee's own, or one several seats show whose turn it is not, moves nobody.
        /// </summary>
        [Theory]
        [InlineData("its turn", true)]
        [InlineData("late in its turn", false)]
        [InlineData("this node's turn", false)]
        [InlineData("the turn of one on the same block", false)]
        [InlineData("the one before it is behind", true)]
        [InlineData("the one before it does not answer", true)]
        [InlineData("it is behind", false)]
        [InlineData("not stalled for long enough", false)]
        public async Task ANodeGoesOver_ToTheElectorWhoseTurnItIs(string when, bool goes)
        {
            var (mine, theirs) = await Split(when == "not stalled for long enough" ? 299 : 610);
            var tips = new Dictionary<int, Shown> { [0] = new(701, theirs.Hash), [1] = new(701, theirs.Hash), [2] = new(701, theirs.Hash), [8] = new(701, theirs.Hash), [9] = new(701, theirs.Hash) };
            if (when == "the one before it is behind") tips[7] = new(700, Hex(700));
            if (when == "the one before it does not answer") tips[7] = new(-1, "");
            if (when == "it is behind") (tips[8], tips[9]) = (new(700, Hex(700)), new(701, mine.Hash));
            if (when == "this node's turn") TurnOf(5);
            else if (when == "the turn of one on the same block") TurnOf(6);
            else if (when.StartsWith("the one before it")) TurnOf(8, after: 7);
            else if (when == "it is behind") TurnOf(9, after: 8);
            else TurnOf(8, second: when == "late in its turn" ? 60 : 59);
            if (when == "not stalled for long enough") Assert.Null(VreeService.CurrentView());
            await SurveyAndTick(tips, new[] { theirs, mine }, survey: VreeService.CurrentView() != null);
            Assert.Equal(goes ? theirs.Hash : mine.Hash, Globals.LastBlock.Hash);
        }

        /// <summary>
        /// The elector whose turn it is shows a certified branch that no node can take whole, or does not serve all of it. This node
        /// ends on the block it had, also when it had taken a part, and is not taken back again in the same turn.
        /// </summary>
        [Theory]
        [InlineData("the last block is not valid")]
        [InlineData("the first block is not valid")]
        [InlineData("a block is not served")]
        public async Task ABranchThatCannotBeTaken_LeavesTheNodeOnItsOwnBlocks(string which)
        {
            var (mine, theirs) = await Split();
            Assert.True((await Takes(RealBlock(Office, made: TimeUtil.GetTime() - 830))).Taken);
            var my702 = Globals.LastBlock;
            Stands(610);
            Block Next(Block below, bool valid)
            {
                var tip = Globals.LastBlock;
                Globals.LastBlock = below;
                try { return Altered(RealBlock(Office, made: TimeUtil.GetTime() - 825), valid); } finally { Globals.LastBlock = tip; }
            }
            var first = Altered(theirs, which != "the first block is not valid");
            var last = Next(first, which != "the last block is not valid");
            TurnOf(8);
            var tips = new Dictionary<int, Shown> { [8] = new(702, last.Hash) };
            var before = StateData.TimesTakenBack;
            await SurveyAndTick(tips, which == "a block is not served" ? new[] { last } : new[] { first, last });
            Assert.Equal((702, my702.Hash, mine.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash, BlockchainData.GetBlockHashByHeight(701)));
            Assert.Equal(702, StateData.StateAppliedThrough);
            var times = StateData.TimesTakenBack;
            Assert.Equal(which == "a block is not served", times == before);
            Assert.InRange(VreeElection.StallSeconds(), 610, 720);
            await SurveyAndTick(tips, new[] { first, last });
            if (which != "a block is not served") Assert.Equal(times, StateData.TimesTakenBack);
            Assert.False(RecoverySourcePolicy.IsActive);
        }

        /// <summary>The block as it is, or with a proof its producer never drew, certified by the committee all the same.</summary>
        private Block Altered(Block block, bool valid)
        {
            if (valid) return block;
            var copy = JsonConvert.DeserializeObject<Block>(JsonConvert.SerializeObject(block))!;
            copy.ValidatorAnswer = "0" + copy.ValidatorAnswer[1..^1] + (copy.ValidatorAnswer[^1] == 'a' ? 'b' : 'a');
            copy.Hash = copy.GetBlockHash();
            copy.ValidatorSignature = SignatureService.CreateSignature(copy.Hash, _seats[9].Key, _seats[9].Pub);
            copy.ConsensusCertificate = Certificate(copy, Office);
            return copy;
        }

        /// <summary>
        /// While an election is open the electors alone decide which block they stand on. A certified correction a caster sends, and casters
        /// that all say they hold the other block, take a node over before that and not after it.
        /// </summary>
        [Theory]
        [InlineData(200, true)]
        [InlineData(610, false)]
        public async Task InAnOpenElection_TheCastersMoveNobody(long stood, bool moved)
        {
            var (mine, theirs) = await Split(stood);
            TurnOf(5);
            if (!moved) await SurveyAndTick(Enumerable.Range(0, 5).ToDictionary(i => i, _ => new Shown(701, theirs.Hash)), new[] { theirs });
            Assert.Equal(!moved, ElectorTurns.Decide());
            await ForkCorrectionService.HandleForkCorrectionAsync(701, JsonConvert.SerializeObject(theirs), AddressOf(0));
            Assert.Equal(moved ? theirs.Hash : mine.Hash, Globals.LastBlock.Hash);
        }

        /// <summary>A node on its own on a dead branch still gets to the chain that goes on: the elector whose turn it is is there.</summary>
        [Fact]
        public async Task ANodeOnADeadBranch_GetsToTheChainThatGoesOn()
        {
            var (_, theirs) = await Split();
            TurnOf(8);
            var (seven, eight) = (new Shown(705, Hex(9_705)), new Shown(705, Hex(9_705)));
            var chain = new Dictionary<int, Shown> { [6] = seven, [7] = seven, [8] = eight, [9] = seven };
            await WithSeats(async _ =>
            {
                Globals.HttpClientFactory = new ClientsOf(NodeHttp.PeerHandlerForTests!);
                await VreeService.RunSurveyAsync(VreeService.CurrentView()!);
                await VreeService.TickAsync();
            }, (seat, path, _) => path == "Health" ? JsonConvert.SerializeObject(new { Height = chain.TryGetValue(seat, out var t) ? t.Height : 705, TipHash = Hex(9_705), Casting = seat < 5 })
                : path == "GetBlockHash/701" ? JsonConvert.SerializeObject(new { theirs.Hash, theirs.Validator, Height = 701, Committed = true })
                : path == "GetBlock/701" ? JsonConvert.SerializeObject(theirs) : "0");
            Assert.Equal(theirs.Hash, Globals.LastBlock.Hash);
        }

        // ── An elected committee that never begins ──────────────────────────────────────────────────────────

        /// <summary>
        /// The electors seat a committee that makes no block and says it is casting. It has as long as the one before it had, and
        /// then the next five take its place. Its members do not come back in the round after that.
        /// </summary>
        [Fact]
        public async Task AnElectedCommitteeThatNeverBegins_IsReplaced_WhateverItSays()
        {
            await NetworkThatEndsTerms(seats: 20);
            Globals.VreeRungReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest);
            TipMade(610);
            Stands(610);
            var ranked = VreeService.CurrentView()!.Epoch.Ranked;
            Assert.Equal(15, ranked.Count);

            async Task<CasterMembershipRecord> Collects(int place, long stood, long sinceRatified = 610)
            {
                Globals.LastBlock.Timestamp = Globals.LastBlockAddedTimestamp = TimeUtil.GetTime() - stood;
                if (CasterMembershipStore.GetCurrent() is { Rung: >= 0, ChangeType: VreeElection.EmergencyElectionChangeType } head)
                    VreeElection.NoteRatified(head.EpochHash, $"{head.RecordHash}{stood}", TimeUtil.GetTime() - sinceRatified);   // seen ratified that long ago
                var seat = _seats.Single(s => s.Address == ranked[place]);
                (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (seat.Address, seat.Key, seat.Pub), seat.Address);
                TurnOf(9, second: 200);
                await SurveyAndTick(Enumerable.Range(0, 20).ToDictionary(i => i, _ => new Shown(700, Hex(700))), Array.Empty<Block>(), casting: _ => true);
                return CasterMembershipStore.GetCurrent()!;
            }
            List<string> Seated(CasterMembershipRecord r) => r.Casters.Select(c => c.Address).ToList();

            var first = await Collects(0, 610);
            Assert.Equal((0, 10), (first.Rung, first.Signatures.Count));
            Assert.Equal(ranked.Take(5).OrderBy(a => a), Seated(first).OrderBy(a => a));

            Assert.Equal(first.RecordHash, (await Collects(5, 1_210, sinceRatified: 590)).RecordHash);
            var second = await Collects(5, 1_270);
            Assert.Equal(ranked.Skip(5).Take(5).OrderBy(a => a), Seated(second).OrderBy(a => a));
            var third = await Collects(10, 1_930);
            Assert.Equal(ranked.Skip(10).OrderBy(a => a), Seated(third).OrderBy(a => a));
        }
    }
}
