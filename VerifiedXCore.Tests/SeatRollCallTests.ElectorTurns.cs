using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>What keeps electors apart or an election from being collected, once a committee that stopped is no longer believed.</summary>
    public partial class SeatRollCallTests
    {
        // ── All electors go, whatever their height ──────────────────────────────────────────────────────────

        /// <summary>
        /// Every seat says it is at <paramref name="tips"/> by its place (at this node's tip otherwise) and serves its chain from
        /// <paramref name="blocks"/>, and this node surveys and takes its turn of the loop; <paramref name="between"/> happens between the two.
        /// Nobody signs for it unless <paramref name="signs"/>. <paramref name="asked"/> is told each path a seat is asked for, and may answer in its place.
        /// </summary>
        private async Task Turn(Dictionary<int, Shown> tips, IEnumerable<Block> blocks, bool signs = false, Func<Task>? between = null, Func<string, string?>? asked = null)
        {
            var served = blocks.GroupBy(b => b.Hash).ToDictionary(g => g.Key, g => g.First());
            Block? At(int seat, long height)
            {
                var block = tips.TryGetValue(seat, out var shown) ? served.GetValueOrDefault(shown.Hash) : null;
                while (block != null && block.Height > height) block = served.GetValueOrDefault(block.PrevHash);
                return block?.Height == height ? block : null;
            }
            await WithSeats(async _ =>
            {
                Globals.HttpClientFactory = new ClientsOf(NodeHttp.PeerHandlerForTests!);
                VreeService.HttpGet = _priorVree.Item2;
                await VreeService.RunSurveyAsync(VreeService.CurrentView()!);
                if (between != null) await between();
                await VreeService.TickAsync();
            }, (seat, path, _) =>
                asked?.Invoke(path) is { } instead ? instead
                : path == "Health" ? JsonConvert.SerializeObject(tips.TryGetValue(seat, out var t) ? new { t.Height, TipHash = t.Hash, Casting = seat < 5 } : new { Globals.LastBlock.Height, TipHash = Globals.LastBlock.Hash, Casting = seat < 5 })
                : path.StartsWith("GetBlock/") && At(seat, long.Parse(path[9..])) is { } b ? JsonConvert.SerializeObject(b)
                : path.StartsWith("GetBlockHash/") && At(seat, long.Parse(path[13..])) is { } h ? JsonConvert.SerializeObject(new { h.Hash, h.Validator, h.Height, Committed = true })
                : path.StartsWith("GetElectionSignature/") ? (signs ? null : "") : "0");
        }

        /// <summary>The committee's certified block on top of <paramref name="below"/>, which this node need not have.</summary>
        private Block Above(Block below, long ago, List<Seat>? office = null, CasterMembershipRecord? carries = null)
        {
            var tip = Globals.LastBlock;
            Globals.LastBlock = below;
            try { return RealBlock(office ?? Office, carries, TimeUtil.GetTime() - ago); } finally { Globals.LastBlock = tip; }
        }

        /// <summary>
        /// The committee gave this node a block more than the others, on its other block. It is the fourth of four that must sign, so it goes
        /// over to their lower block in the turn of any of them, and no correction brings it back.
        /// </summary>
        [Fact]
        public async Task AnElectorOneBlockHigher_GoesOverToTheLowerBlockOfTheOthers()
        {
            var (mine, theirs) = await Split();
            var up = Above(mine, 830);
            Assert.True((await Takes(up)).Taken);
            Stands(610);
            var tips = Enumerable.Range(6, 4).ToDictionary(i => i, _ => new Shown(701, theirs.Hash));
            TurnOf(8);
            await Turn(tips, new[] { theirs });
            Assert.Equal((701, theirs.Hash, 701), (Globals.LastBlock.Height, Globals.LastBlock.Hash, StateData.StateAppliedThrough));
            Assert.InRange(VreeElection.StallSeconds(), 610, 700);                                   // the wait does not begin again
            Assert.True(ElectorTurns.Decide());
            foreach (var block in new[] { mine, up })
                await ForkCorrectionService.HandleForkCorrectionAsync(block.Height, JsonConvert.SerializeObject(block), AddressOf(0));
            Assert.Equal(theirs.Hash, Globals.LastBlock.Hash);
        }

        /// <summary>
        /// Right after a node went over its last survey is of the block it left. A certified correction of a committee member that comes in that
        /// moment does not take it back, in no turn.
        /// </summary>
        [Fact]
        public async Task ACorrectionRightAfterATurn_DoesNotTakeTheNodeBack()
        {
            var (mine, theirs) = await Split();
            var (own, other) = (new Shown(701, mine.Hash), new Shown(701, theirs.Hash));
            foreach (var (seat, to, back) in new[] { (8, theirs, mine), (7, mine, theirs) })
            {
                TurnOf(seat);
                await Turn(Enumerable.Range(6, 4).ToDictionary(i => i, _ => to == theirs ? other : own), new[] { theirs, mine });
                Assert.Equal(to.Hash, Globals.LastBlock.Hash);
                Assert.True(ElectorTurns.Decide());
                await ForkCorrectionService.HandleForkCorrectionAsync(701, JsonConvert.SerializeObject(back), AddressOf(0));
                Assert.Equal(to.Hash, Globals.LastBlock.Hash);
            }
        }

        /// <summary>
        /// An election was ratified on this node's block and has not begun. An elector on the committee's other block takes the node off it neither
        /// by its turn nor by saying that it is a block higher. When it has that block the chain went on there, and the node goes; the
        /// electors that stayed get it back in a turn of theirs. The same when the elected committee announced a maintenance hold.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATipWithARatifiedElection_IsLeftForABlockAboveIt_NotForAWord(bool hold)
        {
            var (mine, theirs) = await Split();
            TurnOf(5);
            await Turn(new(), Array.Empty<Block>(), signs: true);
            var ratified = CasterMembershipStore.GetCurrent()!;
            Assert.Equal((VreeElection.EmergencyElectionChangeType, mine.Hash.ToLowerInvariant()), (ratified.ChangeType, ratified.EpochHash.ToLowerInvariant()));
            if (hold) Pending(VreeElection.MaintenanceHoldChangeType, 702);
            void HoldOver() => VreeElection.NoteRatified(ratified.EpochHash, $"{Guid.NewGuid()}", TimeUtil.GetTime() - 200);

            foreach (var claimed in new[] { new Shown(701, theirs.Hash), new Shown(702, Hex(9_702)) })
            {
                HoldOver();
                TurnOf(8);
                await Turn(new() { [8] = claimed }, new[] { theirs });
                Assert.Equal(mine.Hash, Globals.LastBlock.Hash);
            }

            HoldOver();
            TurnOf(8);
            var up = Above(theirs, 830);
            await Turn(new() { [8] = new(702, up.Hash) }, new[] { theirs, up });
            Assert.Equal((702, up.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));

            // On the other branch the election of this one says nothing.
            Stands(610);
            HoldOver();
            TurnOf(6);
            await Turn(Enumerable.Range(6, 4).ToDictionary(i => i, _ => new Shown(701, mine.Hash)), new[] { mine });
            Assert.Equal(mine.Hash, Globals.LastBlock.Hash);
        }

        /// <summary>
        /// The next committee is ratified and takes over at 1,212, and the outgoing one gives the validators two blocks for 1,211. The record of the rotation
        /// is for both alike, so the electors take turns there as anywhere.
        /// </summary>
        [Fact]
        public async Task TwoBlocksJustBeforeARotationTakesOver_KeepNobodyApart()
        {
            await NetworkThatEndsTerms();
            Globals.VreeRungReplaceHeight = Start;
            DbContext.DB_BtcAttest.GetCollection<CommitteeSeedRow>(CommitteeSeed.Collection).Upsert(new CommitteeSeedRow { TermStartHeight = 1_200, CommittedAtHeight = 1, BitcoinHeight = 1, Seed = Hex(77), SeedFixedAtHeight = 1_140 });
            await RunCommittee(1_150, _ => _seats, Honest);
            TipMade(12);
            await Turn(new(), Array.Empty<Block>(), signs: true);
            var next = CasterMembershipStore.GetCurrent()!;
            Assert.Equal((VreeElection.ScheduledRotationChangeType, 1_212L), (next.ChangeType, next.EffectiveFromHeight));

            await RunCommittee(1_210, _ => _seats, Honest, tip => { if (tip > 1_205) Snapshots(tip); });
            TipMade(900);
            var (mine, theirs) = (Certified(850), Certified(845));
            var (at, why) = await Takes(mine);
            Assert.True(at, why);
            Stands(610);
            VreeElection.NoteRatified(next.EpochHash, "older", TimeUtil.GetTime() - 3_000);            // ratified an hour before the handover
            TurnOf(8);
            await Turn(Enumerable.Range(6, 4).ToDictionary(i => i, _ => new Shown(1_211, theirs.Hash)), new[] { theirs });
            Assert.Equal(theirs.Hash, Globals.LastBlock.Hash);
        }

        /// <summary>
        /// The electors replaced the stopped committee at 700 and their chain goes on, while this node and three others were given the old
        /// committee's blocks up to 703. It gets to the elected chain by the block that carries the election, or by the turn of an
        /// elector there, also when that chain is still the lower one.
        /// </summary>
        [Theory]
        [InlineData("a correction", 702)]
        [InlineData("a turn", 702)]
        [InlineData("a turn", 704)]
        public async Task AnElectorOnTheOldBranch_GetsToTheElectedChain(string by, long electedAt)
        {
            await NetworkThatEndsTerms(seats: 20);
            Globals.VreeRungReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest, Snapshots);
            var (record, refusals) = ElectedAtTheTip(Outside, stood: 1_500);
            Assert.True(record != null, string.Join(" | ", refusals));
            TipMade(1_500);
            var elected = new List<Block>();
            for (var i = 0; i < 4; i++) elected.Add(Above(i == 0 ? Globals.LastBlock : elected[^1], 700 - i * 10, MembersOf(record!), i == 0 ? record : null));
            for (var i = 0; i < 3; i++) { var (taken, why) = await Takes(RealBlock(Office, made: TimeUtil.GetTime() - 1_400 + i * 10)); Assert.True(taken, why); }
            var mine = Globals.LastBlock;
            Stands(610);
            var tips = Enumerable.Range(6, 14).ToDictionary(i => i, i => i <= 8 ? new Shown(703, mine.Hash) : new Shown(electedAt, elected[(int)(electedAt - 701)].Hash));
            TurnOf(by == "a turn" ? 12 : 7);
            await Turn(tips, elected);
            if (by == "a correction")
            {
                Assert.Equal((mine.Hash, true), (Globals.LastBlock.Hash, ElectorTurns.Decide()));
                await ForkCorrectionService.HandleForkCorrectionAsync(701, JsonConvert.SerializeObject(elected[0]), AddressOf(_seats.IndexOf(MembersOf(record!)[0])));
            }
            Assert.Equal(elected[0].Hash, BlockchainData.GetBlockHashByHeight(701));
        }

        /// <summary>
        /// The elector's branch has the block that carries the election, first or on top of one more of the committee that stopped, and the one after it is bad. This
        /// node stays on the elected block and does not go back to its own three: they carry no election, so no fork choice would prefer them. The committee that
        /// stopped does not get it back either, and the next good block of the elected one follows as usual.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABranchThatIsBadAfterTheElectedBlock_LeavesTheNodeOnThatBlock(bool oneBelow)
        {
            await NetworkThatEndsTerms(seats: 20);
            Globals.VreeRungReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest, Snapshots);
            TipMade(1_500);
            var shared = Globals.LastBlock;
            var ordinary = Above(shared, 1_405);
            if (oneBelow) Assert.True((await Takes(ordinary)).Taken);
            var (record, refusals) = ElectedAtTheTip(Outside, stood: oneBelow ? 1_405 : 1_500);
            Assert.True(record != null, string.Join(" | ", refusals));
            if (oneBelow) Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(700));
            var elected = Above(oneBelow ? ordinary : shared, 700, MembersOf(record!), record);
            var (good, bad) = (Above(elected, 690, MembersOf(record!)), Altered(Above(elected, 689, MembersOf(record!)), false));
            var own = new List<Block>();
            for (var i = 0; i < 3; i++) { own.Add(RealBlock(Office, made: TimeUtil.GetTime() - 1_400 + i * 10)); var (taken, why) = await Takes(own[i]); Assert.True(taken, why); }
            Stands(610);
            TurnOf(12);
            var began = ElectorTurns.Now();
            await Turn(new() { [12] = new(bad.Height, bad.Hash) }, new[] { ordinary, elected, bad });
            Assert.Equal((elected.Height, elected.Hash, elected.Height), (Globals.LastBlock.Height, Globals.LastBlock.Hash, StateData.StateAppliedThrough));

            ElectorTurns.Now = () => began + 100;
            await ForkCorrectionService.HandleForkCorrectionAsync(701, JsonConvert.SerializeObject(own[0]), AddressOf(0));
            Assert.Equal(elected.Hash, Globals.LastBlock.Hash);
            var (next, refused) = await Takes(good);
            Assert.True(next, refused);
        }

        // ── How far a turn takes a node back ────────────────────────────────────────────────────────────────

        /// <summary>
        /// The branch of the elector whose turn it is parts from this node's chain some blocks down, and its first block cannot be taken. The node
        /// ends on its own blocks, however many they were. Where nothing is final yet it goes back no further than a chain does by itself, as
        /// deeper blocks may have been paid for on Bitcoin.
        /// </summary>
        [Theory]
        [InlineData(10, true, true, true)]
        [InlineData(15, true, true, true)]
        [InlineData(15, true, false, true)]
        [InlineData(10, false, false, true)]
        [InlineData(11, false, false, false)]
        public async Task ATurn_LeavesANodeOnTheBranchOrOnAllItsOwnBlocks(int deep, bool final, bool broken, bool wentBack)
        {
            await NetworkThatEndsTerms();
            Globals.VreeRungReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest, Snapshots);
            TipMade(1_500);
            var theirs = new List<Block>();
            for (var i = 0; i < deep; i++) theirs.Add(i == 0 ? Altered(Above(Globals.LastBlock, 1_395), !broken) : Above(theirs[^1], 1_395 - i * 10));
            for (var i = 0; i < deep; i++) { var (taken, why) = await Takes(RealBlock(Office, made: TimeUtil.GetTime() - 1_400 + i * 10)); Assert.True(taken, why); }
            var mine = Globals.LastBlock;
            Stands(610);
            if (!final) Globals.FinalityEnforceHeight = long.MaxValue;
            TurnOf(8);
            var before = StateData.TimesTakenBack;
            await Turn(new() { [8] = new(mine.Height, theirs[^1].Hash) }, theirs);
            Assert.Equal(wentBack, StateData.TimesTakenBack != before);
            Assert.Equal((mine.Height, wentBack && !broken ? theirs[^1].Hash : mine.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.Equal(mine.Height, StateData.StateAppliedThrough);
        }

        // ── Branches longer than a turn ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The committee ran two chains side by side from 700 on, <paramref name="deep"/> blocks each, and then stopped both. This node holds the first. What the
        /// electors on the other serve: that branch, with <paramref name="bad"/> of its blocks (from 0) one no node can take, and the blocks below it.
        /// </summary>
        private async Task<(List<Block> Mine, List<Block> Theirs, List<Block> Served)> LongSplit(int deep, int? bad = null)
        {
            await NetworkThatEndsTerms();
            Globals.VreeRungReplaceHeight = Start;
            if (deep > 500) Globals.DrawnCommitteeHeight = long.MaxValue;                          // the terms of this network are shorter
            await RunCommittee(700, _ => _seats, Honest, Snapshots);
            var ago = 1_000L + deep * 10;
            TipMade(ago + 10);
            var (mine, theirs) = (new List<Block>(), new List<Block>());
            for (var i = 0; i < deep; i++)
            {
                var next = Above(i == 0 ? Globals.LastBlock : theirs[^1], ago - 5 - i * 10);
                theirs.Add(i == bad ? Altered(next, false) : next);
            }
            for (var i = 0; i < deep; i++)
            {
                mine.Add(RealBlock(Office, made: TimeUtil.GetTime() - ago + i * 10));
                var (taken, why) = await Takes(mine[i]);
                Assert.True(taken, why);
            }
            Stands(610);
            return (mine, theirs, BlockchainData.GetBlocks().Find(x => x.Height <= 700).Concat(theirs).ToList());
        }

        /// <summary>The next turn of the elector at this place after <paramref name="turn"/>, five seconds into it.</summary>
        private long NextTurnOf(int seat, long turn)
        {
            var electors = _seats.Skip(5).Select(s => s.Address).ToList();
            do turn++; while (ElectorTurns.OrderIn(turn, VreeService.CurrentView()!.Epoch.Seed, electors)[0] != _seats[seat].Address);
            ElectorTurns.Now = () => turn * ElectorTurns.TurnSeconds + 5;
            return turn;
        }

        /// <summary>
        /// The branches part so far down that a turn is too short for all of the other one: the time is up after <paramref name="aTurn"/> blocks, or an elector gives no more than those.
        /// This node begins at the first turn, stays where that took it, and goes on from there in the next turn of any elector on the branch. Nothing takes it back meanwhile, though the turn
        /// took longer than its last survey counts for and most casters have the branch it left.
        /// </summary>
        [Theory]
        [InlineData(95, 60, false)]
        [InlineData(350, 200, false)]
        [InlineData(350, 200, true)]
        [InlineData(1_000, 600, false)]
        public async Task ElectorsOnTwoLongBranches_ComeTogetherInTwoTurns(int deep, int aTurn, bool givesNoMore)
        {
            var (mine, theirs, served) = await LongSplit(deep);
            var tip = new Shown(700 + deep, theirs[^1].Hash);
            var (turn, times, before) = (0L, StateData.TimesTakenBack, 0);
            foreach (var (seat, reached) in new[] { (8, 700 + aTurn), (7, 700 + deep) })
            {
                turn = NextTurnOf(seat, turn);
                await Turn(new() { [7] = tip, [8] = tip }, served, asked: path =>
                {
                    if (StateData.TimesTakenBack == times) before++;
                    if (seat != 8 || !path.StartsWith("GetBlock/") || long.Parse(path[9..]) is var height && height < reached) return null;
                    if (height == reached && StateData.TimesTakenBack != times)
                    {
                        SurveyWasMade(TermEndService.HeldSeconds + 10);
                        if (!givesNoMore) _seconds += TermEndService.HeldSeconds;                   // it still gives this one
                    }
                    return givesNoMore && height > reached && height < tip.Height ? "0" : null;
                });
                Assert.InRange(before, 1, 60);                                                       // looked for, not walked down to
                Assert.Equal((reached, theirs[reached - 701].Hash, reached), (Globals.LastBlock.Height, Globals.LastBlock.Hash, StateData.StateAppliedThrough));
                Assert.InRange(VreeElection.StallSeconds(), 610, 1_000);
                Assert.False(File.Exists(ElectorTurns.OwnBlocksFile));

                Assert.True(ElectorTurns.Decide());
                await WithSeats(async _ =>
                {
                    Globals.HttpClientFactory = new ClientsOf(NodeHttp.PeerHandlerForTests!);
                    typeof(ForkDetectionService).GetField("_nextAttemptUtc", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, DateTime.MinValue);
                    for (var i = 0; i < 2; i++) await ForkDetectionService.CheckAsync("test");
                }, (_, path, _) =>
                {
                    if (path.StartsWith("GetBlockHeight")) return $"{tip.Height}";
                    var its = path.StartsWith("GetBlock") ? long.Parse(path[(path.IndexOf('/') + 1)..]) is var h && h > 700 ? mine[(int)h - 701] : BlockchainData.GetBlockByHeight(h) : null;
                    return its == null ? "0" : JsonConvert.SerializeObject(path.StartsWith("GetBlockHash/") ? new { its.Hash, its.Validator, its.Height, Committed = true } : its);
                });
                Assert.Equal((reached, theirs[reached - 701].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
                if (reached == 700 + aTurn) (times, before) = (-1, 1);                               // it is taken back once
            }
        }

        /// <summary>This node's last survey was made this many seconds earlier than it was.</summary>
        private static void SurveyWasMade(long earlier)
        {
            var field = typeof(VreeService).GetField("_survey", BindingFlags.NonPublic | BindingFlags.Static)!;
            var at = field.FieldType.GetProperty("At")!;
            at.SetValue(field.GetValue(null), (long)at.GetValue(field.GetValue(null))! - earlier);
        }

        /// <summary>Few enough blocks are named one after the other that there is time for them however slowly each is given.</summary>
        [Fact]
        public void TheBlocksNamedOneAfterTheOther_FitTheTimeForThem() =>
            Assert.True(ElectorTurns.NamedBlocks * TermEndService.ReplyTimeout.TotalSeconds <= TermEndService.BranchSeconds);

        /// <summary>
        /// An election was ratified on this node's block and has not begun. An elector on a long branch says that it is a block higher. When it does not give that block this node is
        /// not taken back at all, and when the time is up on the way it gets its own blocks back. It leaves its block only for the one above it.
        /// </summary>
        [Fact]
        public async Task ATipWithARatifiedElection_IsNotLeftForPartOfALongBranch()
        {
            var (mine, theirs, served) = await LongSplit(60);
            TurnOf(5);
            await Turn(new(), Array.Empty<Block>(), signs: true);
            var ratified = CasterMembershipStore.GetCurrent()!;
            Assert.Equal(VreeElection.EmergencyElectionChangeType, ratified.ChangeType);
            var up = Above(theirs[^1], 830);
            var turn = 0L;
            foreach (var how in new[] { "the block is not given", "the time is up", "all is given" })
            {
                VreeElection.NoteRatified(ratified.EpochHash, $"{Guid.NewGuid()}", TimeUtil.GetTime() - 200);
                turn = NextTurnOf(8, turn);
                var times = StateData.TimesTakenBack;
                await Turn(new() { [8] = new(761, up.Hash) }, served.Append(up), asked: path =>
                {
                    if (how == "the time is up" && path == "GetBlock/720" && StateData.TimesTakenBack != times) _seconds += TermEndService.HeldSeconds;
                    return how == "the block is not given" && path == "GetBlock/761" ? "0" : null;
                });
                Assert.Equal(how == "the block is not given", StateData.TimesTakenBack == times);
                Assert.Equal(how == "all is given" ? up.Hash : mine[^1].Hash, Globals.LastBlock.Hash);
            }
        }

        /// <summary>The election is ratified on this node's block while it looks for where the elector's long branch parts, and the time is up on the way. It gets its own blocks back.</summary>
        [Fact]
        public async Task ATipWhoseElectionIsRatifiedMeanwhile_IsNotLeftForPartOfALongBranch()
        {
            var (mine, theirs, served) = await LongSplit(60);
            NextTurnOf(8, 0);
            var times = StateData.TimesTakenBack;
            await Turn(new() { [8] = new(760, theirs[^1].Hash) }, served, asked: path =>
            {
                if (path.StartsWith("GetBlockHash/"))
                    VreeElection.NoteRatified(new CasterMembershipRecord { ChangeType = VreeElection.EmergencyElectionChangeType, EpochHash = mine[^1].Hash, RecordHash = Hex(1), EffectiveFromHeight = 761 });
                if (path == "GetBlock/720" && StateData.TimesTakenBack != times) _seconds += TermEndService.HeldSeconds;
                return null;
            });
            Assert.NotEqual(times, StateData.TimesTakenBack);
            Assert.Equal((760, mine[^1].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>A block far up the other branch is one no node can take. This node gets its own blocks back, more than it would keep in memory.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(40)]
        public async Task ALongBranchThatIsBad_LeavesTheNodeOnAllItsOwnBlocks(int bad)
        {
            var (mine, theirs, served) = await LongSplit(320, bad);
            NextTurnOf(8, 0);
            var times = StateData.TimesTakenBack;
            await Turn(new() { [8] = new(1_020, theirs[^1].Hash) }, served);
            Assert.NotEqual(times, StateData.TimesTakenBack);
            Assert.Equal((1_020, mine[^1].Hash, 1_020), (Globals.LastBlock.Height, Globals.LastBlock.Hash, StateData.StateAppliedThrough));
            Assert.All(mine, b => Assert.Equal(b.Hash, BlockchainData.GetBlockHashByHeight(b.Height)));
            Assert.False(File.Exists(ElectorTurns.OwnBlocksFile));
        }

        /// <summary>
        /// The elector names one block and gives another one, as good, in its place when this node comes to it. The node has not got to where it was going: it stays on the block
        /// below, which both stand on, and gets to the elector's block in a later turn.
        /// </summary>
        [Fact]
        public async Task AnotherBlockInPlaceOfTheOneNamed_IsNotTakenForIt()
        {
            var (_, theirs, served) = await LongSplit(60);
            var other = Above(theirs[^2], 1_000);
            Assert.NotEqual(theirs[^1].Hash, other.Hash);
            var (turn, times) = (NextTurnOf(8, 0), StateData.TimesTakenBack);
            await Turn(new() { [8] = new(760, theirs[^1].Hash) }, served, asked: path => path == "GetBlock/760" && StateData.TimesTakenBack != times ? JsonConvert.SerializeObject(other) : null);
            Assert.NotEqual(times, StateData.TimesTakenBack);
            Assert.Equal((759, theirs[^2].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));

            NextTurnOf(8, turn);
            await Turn(new() { [8] = new(760, theirs[^1].Hash) }, served);
            Assert.Equal((760, theirs[^1].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>
        /// An elector says that its branch parts from this node's further up than it does, or at the last final block, or stops saying where, or says it so slowly that the time for it is up,
        /// or this node is stopped while it asks, or cannot keep its own blocks for the way back. Nothing is taken back, and the rest of the turn is left to other repairs.
        /// </summary>
        [Theory]
        [InlineData("further up")]
        [InlineData("at the last final block")]
        [InlineData("not said")]
        [InlineData("said too slowly")]
        [InlineData("this node is stopped")]
        [InlineData("own blocks not kept")]
        public async Task ALongBranchThatCannotBeTaken_TakesNothingBack(string how)
        {
            var (mine, theirs, served) = await LongSplit(320);
            NextTurnOf(8, 0);
            var began = ElectorTurns.Now();
            var (times, asked, final) = (StateData.TimesTakenBack, 0, Finality.FinalThrough()!.Value);
            var closing = Task.CompletedTask;
            if (how == "own blocks not kept") Directory.CreateDirectory(ElectorTurns.OwnBlocksFile);
            await Turn(new() { [8] = new(1_020, theirs[^1].Hash) }, served, asked: path =>
            {
                if (!path.StartsWith("GetBlockHash/")) return null;
                var height = long.Parse(path[13..]);
                asked++;
                if (how == "said too slowly" && asked == 3) _seconds += TermEndService.BranchSeconds;
                if (how == "this node is stopped" && asked == 3)
                {
                    closing = Task.Run(() => { using (DbBackgroundWork.BeginClose()) { } });
                    Assert.True(SpinWait.SpinUntil(() => DbBackgroundWork.CloseRequested, 5_000));
                }
                return how == "further up" && height is > 700 and < 800 ? JsonConvert.SerializeObject(new { mine[(int)height - 701].Hash, Validator = "", Height = height, Committed = true })
                    : how == "at the last final block" && height == final ? JsonConvert.SerializeObject(new { Hash = Hex(1), Validator = "", Height = height, Committed = true })
                    : how == "not said" && height < 900 ? "0" : null;
            });
            await closing;
            Assert.InRange(asked, 2, how is "said too slowly" or "this node is stopped" ? 3 : 20);
            Assert.Equal((times, mine[^1].Hash), (StateData.TimesTakenBack, Globals.LastBlock.Hash));
            ElectorTurns.Now = () => began + 100;
            Assert.False(ElectorTurns.Decide());
        }

        /// <summary>
        /// When a node could not go over in a turn, what else may bring it to where the others are does so in the rest of it: it may be on a dead
        /// branch too far away for a turn. The next turn begins with nobody moving it, and one that went over is not moved either.
        /// </summary>
        [Theory]
        [InlineData("the branch is not given", false)]
        [InlineData("the branch parts too far down", false)]
        [InlineData("it went over", true)]
        [InlineData("the elector is on the same block", true)]
        public async Task ANodeThatCouldNotGoOver_IsNotLeftToTheTurns(string how, bool decide)
        {
            Dictionary<int, Shown> tips;
            var blocks = new List<Block>();
            if (how == "the branch parts too far down")                                              // nothing is final, and it is eleven blocks up
            {
                await NetworkThatEndsTerms();
                Globals.VreeRungReplaceHeight = Start;
                await RunCommittee(700, _ => _seats, Honest, Snapshots);
                TipMade(1_500);
                for (var i = 0; i < 14; i++) blocks.Add(Above(i == 0 ? Globals.LastBlock : blocks[^1], 1_395 - i * 10));
                for (var i = 0; i < 11; i++) { var (taken, why) = await Takes(RealBlock(Office, made: TimeUtil.GetTime() - 1_400 + i * 10)); Assert.True(taken, why); }
                Stands(610);
                Globals.FinalityEnforceHeight = long.MaxValue;
                tips = Enumerable.Range(6, 4).ToDictionary(i => i, _ => new Shown(714, blocks[^1].Hash));
            }
            else
            {
                var (mine, theirs) = await Split();
                if (how == "it went over") blocks.Add(theirs);
                tips = new() { [8] = new(701, how == "the elector is on the same block" ? mine.Hash : theirs.Hash) };
            }
            TurnOf(8);
            var began = ElectorTurns.Now();
            await Turn(tips, blocks);
            foreach (var (later, expected) in new[] { (0, true), (54, true), (55, decide), (234, decide), (235, true) })
            {
                ElectorTurns.Now = () => began + later;
                Assert.Equal((later, expected), (later, ElectorTurns.Decide()));
            }
        }

        /// <summary>
        /// The elector gives the first block of its branch and not the second, and this node's own store cannot be read when it goes back to its own blocks. Then too others may move it in the
        /// rest of the turn.
        /// </summary>
        [Fact]
        public async Task ANodeWhoseOwnBlocksCouldNotBePutBack_IsNotLeftToTheTurns()
        {
            var (mine, theirs) = await Split();
            Assert.True((await Takes(Above(mine, 830))).Taken);
            Stands(610);
            var next = Above(theirs, 835);
            var unreadable = false;
            TurnOf(8);
            var began = ElectorTurns.Now();
            await WithSeats(async _ =>
            {
                Globals.HttpClientFactory = new ClientsOf(NodeHttp.PeerHandlerForTests!);
                VreeService.HttpGet = _priorVree.Item2;
                await VreeService.RunSurveyAsync(VreeService.CurrentView()!);
                try { await ElectorTurns.TakeTurnAsync(VreeService.CurrentView()!, Globals.ValidatorAddress); }
                catch (NodeStateFaultException) { }
            }, (seat, path, _) =>
            {
                if (path == "Health") return seat == 8 ? JsonConvert.SerializeObject(new { next.Height, TipHash = next.Hash, Casting = false }) : JsonConvert.SerializeObject(new { Globals.LastBlock.Height, TipHash = Globals.LastBlock.Hash, Casting = seat < 5 });
                if (path == "GetBlock/701") return JsonConvert.SerializeObject(theirs);
                if (path != "GetBlock/702" || unreadable) return "0"; // nor when it is asked again
                var stored = BlockchainData.GetBlocks().FindOne(x => x.Height == 701);
                if (stored.Hash != theirs.Hash) return JsonConvert.SerializeObject(next);
                (stored.Hash, unreadable) = ("", true);                                                 // asked once more when this node has the first of them
                BlockchainData.GetBlocks().DeleteManySafe(x => x.Height == 701);
                BlockchainData.GetBlocks().InsertSafe(stored);
                return "0";
            });
            Assert.Equal((true, 701L, theirs.Hash), (unreadable, Globals.LastBlock.Height, Globals.LastBlock.Hash));
            ElectorTurns.Now = () => began + 60;
            Assert.False(ElectorTurns.Decide());
        }

        /// <summary>
        /// An elector named a block in its turn and did not give it. In the last seconds of that turn a committee member corrects this node, and a peer says it
        /// is a block higher and gives none, so the correction waits for it. This node still goes over at the start of the next turn.
        /// </summary>
        [Fact]
        public async Task ACorrectionAtTheEndOfAFailedTurn_DoesNotTakeTheNextOne()
        {
            var (mine, theirs) = await Split();
            var spare = Above(BlockchainData.GetBlockByHeight(700)!, 800);
            var electors = _seats.Skip(5).Select(s => s.Address).ToList();
            var seed = VreeService.CurrentView()!.Epoch.Seed;
            var turn = Enumerable.Range(1, 100_000).First(t => ElectorTurns.OrderIn(t, seed, electors)[0] == _seats[8].Address && ElectorTurns.OrderIn(t + 1, seed, electors)[0] == _seats[6].Address);
            var tips = new Dictionary<int, Shown> { [6] = new(701, theirs.Hash), [7] = new(701, theirs.Hash), [8] = new(701, Hex(8_888)), [9] = new(701, theirs.Hash) };
            ElectorTurns.Now = () => turn * ElectorTurns.TurnSeconds + 5;
            await Turn(tips, new[] { theirs });
            Assert.Equal(mine.Hash, Globals.LastBlock.Hash);

            var peer = new NodeInfo { NodeIP = AddressOf(0), NodeHeight = 702 };
            Assert.True(Globals.Nodes.TryAdd(peer.NodeIP, peer));
            P2PClient.UpdateMaxHeight(702);
            try
            {
                ElectorTurns.Now = () => turn * ElectorTurns.TurnSeconds + 238;
                var correction = Task.Run(() => ForkCorrectionService.HandleForkCorrectionAsync(701, JsonConvert.SerializeObject(spare), AddressOf(0)));
                Assert.True(SpinWait.SpinUntil(() => Globals.LastBlock.Hash == spare.Hash && ForkRecoveryUtility.IsRecoveryInProgress, 10_000));
                ElectorTurns.Now = () => (turn + 1) * ElectorTurns.TurnSeconds + 5;
                for (var look = 0; look < 15 && Globals.LastBlock.Hash != theirs.Hash; look++)
                {
                    await Turn(tips, new[] { theirs });
                    await Task.Delay(1_000);
                }
                Assert.Equal(theirs.Hash, Globals.LastBlock.Hash);
                P2PClient.UpdateMaxHeight(-1);
                Globals.Nodes.TryRemove(peer.NodeIP, out _);
                BlockDownloadService.RequestAbort();
                await correction;
            }
            finally
            {
                Globals.Nodes.TryRemove(peer.NodeIP, out _);
                P2PClient.UpdateMaxHeight(-1);
            }
        }

        /// <summary>
        /// An elector named a block in its turn and did not give it, and in the rest of that turn fork detection looks for the block three casters name. The next turn
        /// begins while it asks the first of them. It asks nobody else then and moves this node nowhere, which goes over to the elector whose turn it is.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AForkCheckAtTheEndOfAFailedTurn_DoesNotTakeTheNextOne(bool given)
        {
            var (mine, theirs) = await Split();
            var spare = Enumerable.Range(700, 100).Select(ago => Above(BlockchainData.GetBlockByHeight(700)!, ago)).First(b => string.CompareOrdinal(b.Hash, mine.Hash) < 0); // one that wins
            TurnOf(8);
            var began = ElectorTurns.Now();
            await Turn(new() { [8] = new(701, Hex(8_888)) }, Array.Empty<Block>());
            ElectorTurns.Now = () => began + 200;
            Assert.False(ElectorTurns.Decide());
            var asked = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
            await WithSeats(async _ =>
            {
                Globals.HttpClientFactory = new ClientsOf(NodeHttp.PeerHandlerForTests!);
                VreeService.HttpGet = _priorVree.Item2;
                for (var i = 0; i < 2; i++) await ForkDetectionService.CheckAsync("test");           // the first look begins the count
            }, (seat, path, _) =>
            {
                var its = seat < 3 ? spare : seat < 5 ? mine : theirs;
                if (path == "GetBlockHash/700") return JsonConvert.SerializeObject(new { Hash = BlockchainData.GetBlockHashByHeight(700), Validator = "", Height = 700, Committed = true });
                if (path == "GetBlockHash/701") return JsonConvert.SerializeObject(new { its.Hash, its.Validator, its.Height, Committed = true });
                if (path.StartsWith("GetBlockHeight")) return "701";
                if (path != "GetBlock/701" || seat >= 3) return "0";
                asked[seat] = true;
                ElectorTurns.Now = () => began + ElectorTurns.TurnSeconds;
                return given ? JsonConvert.SerializeObject(spare) : "0";
            });
            Assert.Equal((1, mine.Hash), (asked.Count, Globals.LastBlock.Hash));
            TurnOf(6);
            await Turn(new() { [6] = new(701, theirs.Hash) }, new[] { theirs });
            Assert.Equal(theirs.Hash, Globals.LastBlock.Hash);
        }

        /// <summary>
        /// The turns of two electors fail, and each time fork detection looks for the block three casters name until the next turn ends its search. The first caster it asks does not
        /// give the block. The second search begins with another.
        /// </summary>
        [Fact]
        public async Task ASearchThatANewTurnEnded_GoesOnWithTheNextPeer()
        {
            var (mine, theirs) = await Split();
            var spare = Enumerable.Range(700, 700).Select(ago => Above(BlockchainData.GetBlockByHeight(700)!, ago)).First(b => string.CompareOrdinal(b.Hash, mine.Hash) < 0);
            var asked = new System.Collections.Concurrent.ConcurrentQueue<int>();
            foreach (var elector in new[] { 8, 9 })
            {
                TurnOf(elector);
                var starts = ElectorTurns.Now();
                await Turn(new() { [elector] = new(701, Hex(8_888)) }, Array.Empty<Block>());
                ElectorTurns.Now = () => starts + 200;
                Assert.False(ElectorTurns.Decide());
                await WithSeats(async _ =>
                {
                    Globals.HttpClientFactory = new ClientsOf(NodeHttp.PeerHandlerForTests!);
                    VreeService.HttpGet = _priorVree.Item2;
                    typeof(ForkDetectionService).GetField("_nextAttemptUtc", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, DateTime.MinValue);   // the wait between two searches is over
                    for (var i = 0; i < 2; i++) await ForkDetectionService.CheckAsync("test");
                }, (seat, path, _) =>
                {
                    var its = seat < 3 ? spare : seat < 5 ? mine : theirs;
                    if (path == "GetBlockHash/700") return JsonConvert.SerializeObject(new { Hash = BlockchainData.GetBlockHashByHeight(700), Validator = "", Height = 700, Committed = true });
                    if (path == "GetBlockHash/701") return JsonConvert.SerializeObject(new { its.Hash, its.Validator, its.Height, Committed = true });
                    if (path.StartsWith("GetBlockHeight")) return "701";
                    if (path != "GetBlock/701" || seat >= 3) return "0";
                    asked.Enqueue(seat);
                    ElectorTurns.Now = () => starts + ElectorTurns.TurnSeconds;
                    return "0";
                });
            }
            // Each search retries its peer once before the next search moves on.
            var peers = asked.ToArray();
            Assert.Equal(4, peers.Length);
            Assert.Equal(peers[0], peers[1]);
            Assert.NotEqual(peers[1], peers[2]);
            Assert.Equal(peers[2], peers[3]);
        }

        /// <summary>
        /// The committee announced an hour's hold that counts from the block below the tip, and the hour is over. In an elector's turn this node goes over to two blocks the
        /// committee made just now. The hold does not begin again.
        /// </summary>
        [Fact]
        public async Task ABlockBelowTheTipMadeAnew_DoesNotBeginAHoldAgain()
        {
            var (mine, _) = await Split(3_610);
            var root = BlockchainData.GetBlockByHeight(700)!;
            Assert.True((await Takes(Above(mine, 840))).Taken);
            var head = CasterMembershipStore.GetCurrent()!;
            var hold = new CasterMembershipRecord
            {
                RecordSeq = head.RecordSeq + 1, EffectiveFromHeight = 702, PrevRecordHash = head.RecordHash,
                ChangeType = VreeElection.MaintenanceHoldChangeType, HoldSeconds = 3_600, Casters = head.Casters,
            };
            hold.RecordHash = CasterMembershipStore.ComputeRecordHash(hold);
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(hold.RecordSeq, hold);
            CasterMembershipStore.InvalidateCache();
            var stored = BlockchainData.GetBlocks().FindOne(x => x.Height == 701);
            stored.Timestamp = TimeUtil.GetTime() - 3_700;
            BlockchainData.GetBlocks().DeleteManySafe(x => x.Height == 701);
            BlockchainData.GetBlocks().InsertSafe(stored);
            Stands(3_610);
            string Refused()
            {
                VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: false);
                return VreeService.AnswerSignature(702, 0).Refusal;
            }
            Assert.Equal("", Refused());
            var one = Above(root, 20);
            var two = Above(one, 10);
            TurnOf(8);
            await Turn(new() { [8] = new(702, two.Hash) }, new[] { one, two });
            Assert.Equal((702, two.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.Equal("", Refused());
        }

        /// <summary>
        /// This node has fifteen blocks of its own above the common one, and the elector's branch turns out to be bad after they were taken back. That is past the
        /// first minute of the turn. While this node puts its blocks back, a committee member corrects it: with another block for the height it is at, or for the one
        /// it is about to put back. It gets all its blocks back.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task ACorrectionWhileTheOwnBlocksArePutBack_DoesNotTakeThemAway(int above)
        {
            const int deep = 15;
            await NetworkThatEndsTerms();
            Globals.VreeRungReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest, Snapshots);
            TipMade(1_500);
            var made = TimeUtil.GetTime();                                                           // read once: a block made a second later is another one
            var (theirs, spares) = (new List<Block>(), new Dictionary<long, string>());
            for (var i = 0; i < deep; i++) theirs.Add(i == 0 ? Altered(Above(Globals.LastBlock, 1_395), false) : Above(theirs[^1], 1_395 - i * 10));
            for (var i = 0; i < deep; i++)
            {
                spares[Globals.LastBlock.Height + 1] = JsonConvert.SerializeObject(RealBlock(Office, made: made - 1_399 + i * 10));
                var (taken, why) = await Takes(RealBlock(Office, made: made - 1_400 + i * 10));
                Assert.True(taken, why);
            }
            var mine = Globals.LastBlock;
            Stands(610);
            TurnOf(8);
            var (began, before) = (ElectorTurns.Now(), StateData.TimesTakenBack);
            ElectorTurns.Now = () => began + (StateData.TimesTakenBack == before ? 0 : ElectorTurns.BeginSeconds);
            var (certified, corrected) = (ForkCorrectionService.HasValidCertificate, new List<long>());
            ForkCorrectionService.HasValidCertificate = block =>
            {
                // Asked of each block right before it is judged: here of the sixth that comes back, and nobody waits for a moment that may have passed.
                if (StateData.TimesTakenBack != before && corrected.Count == 0 && Globals.LastBlock.Height == 705)
                {
                    corrected.Add(705 + above);
                    Task.Run(() => ForkCorrectionService.HandleForkCorrectionAsync(705 + above, spares[705 + above], AddressOf(0))).GetAwaiter().GetResult();
                }
                return certified(block);
            };
            try { await Turn(new() { [8] = new(mine.Height, theirs[^1].Hash) }, theirs); }
            finally { ForkCorrectionService.HasValidCertificate = certified; }
            Assert.NotEqual(before, StateData.TimesTakenBack);
            Assert.Equal(new[] { 705L + above }, corrected);
            Assert.Equal((mine.Height, mine.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.False(ElectorTurns.Decide());                                                     // and it failed: the rest of the turn is not the turns'
        }

        /// <summary>
        /// The committee gave three of five electors one block and many more on top of it, and this node another. At every survey of it a committee member sends it
        /// one more certified block for that height, as a survey of a tip that is gone begins no turn. It is not moved, and goes over.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(11)]
        public async Task CorrectionsAtEachSurvey_KeepNoElectorFromItsTurn(int lead)
        {
            var (_, theirs) = await Split(620);
            var chain = new List<Block> { theirs };
            for (var i = 0; i < lead; i++) chain.Add(Above(chain[^1], 830 - i));
            var spare = Above(BlockchainData.GetBlockByHeight(700)!, 800);
            var top = new Shown(701 + lead, chain[^1].Hash);
            TurnOf(6);
            await Turn(new() { [6] = top, [7] = top, [8] = top }, chain, between: () => ForkCorrectionService.HandleForkCorrectionAsync(701, JsonConvert.SerializeObject(spare), AddressOf(0)));
            Assert.Equal((702, chain[1].Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>
        /// A node went over in a turn, down to a lower block or up by one of several, and by the survey from before most others are ahead of it. A correction
        /// does not take it back before the next one.
        /// </summary>
        [Theory]
        [InlineData("down", 705)]
        [InlineData("down", 900)]
        [InlineData("up", 705)]
        [InlineData("up", 900)]
        public async Task ANodeThatWentOver_StaysThere_ThoughMostWereAhead(string way, long claimed)
        {
            var (mine, theirs) = await Split();
            var up = Above(way == "down" ? mine : theirs, 830);
            var top = Above(up, 820);
            var (a, b) = way == "down" ? (new Shown(702, up.Hash), new Shown(702, up.Hash)) : (new(703, top.Hash), new Shown(703, top.Hash));
            if (claimed == 900) (a, b) = (new(claimed, Hex(1)), new(claimed, Hex(1)));
            if (way == "down") Assert.True((await Takes(up)).Taken);
            Stands(610);
            VreeElection.NoteReached(new Block { Height = 702, Hash = up.Hash }, TimeUtil.GetTime() - 610); // it was there before: no progress any more
            TurnOf(8);
            await Turn(new() { [6] = a, [7] = b, [8] = way == "down" ? new(701, theirs.Hash) : new(703, top.Hash), [9] = new(claimed, Hex(2)) }, new[] { theirs, up, top });
            var went = way == "down" ? theirs : up;
            Assert.Equal((went.Height, went.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            await ForkCorrectionService.HandleForkCorrectionAsync(701, JsonConvert.SerializeObject(mine), AddressOf(0));
            Assert.Equal((went.Height, went.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
        }

        /// <summary>
        /// A new committee certifies two first blocks. Both carry its election, as each must, so neither is what the electors decided against the
        /// other, and no correction takes an elector from one to the other while an election is open.
        /// </summary>
        [Fact]
        public async Task TwoFirstBlocksOfANewCommittee_AreNoReasonToGoOver()
        {
            await NetworkThatEndsTerms(seats: 20);
            Globals.VreeRungReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest, Snapshots);
            var (record, refusals) = ElectedAtTheTip(Outside, stood: 1_500);
            Assert.True(record != null, string.Join(" | ", refusals));
            TipMade(1_500);
            var members = MembersOf(record!);
            var self = _seats.First(s => !members.Contains(s) && _seats.IndexOf(s) >= 5);
            (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (self.Address, self.Key, self.Pub), self.Address);
            var (mine, theirs) = (RealBlock(members, record, TimeUtil.GetTime() - 850), RealBlock(members, record, TimeUtil.GetTime() - 845));
            Assert.True((await Takes(mine)).Taken);
            var sender = AddressOf(_seats.IndexOf(members[0]));
            Stands(200);                                                                             // no election is open: as before
            await ForkCorrectionService.HandleForkCorrectionAsync(701, JsonConvert.SerializeObject(theirs), sender);
            Assert.Equal(theirs.Hash, Globals.LastBlock.Hash);
            Stands(610);
            ElectorTurns.Now = () => 200;                                                            // too late in a turn to go over
            await Turn(new(), Array.Empty<Block>());
            Assert.True(ElectorTurns.Decide());
            await ForkCorrectionService.HandleForkCorrectionAsync(701, JsonConvert.SerializeObject(mine), sender);
            Assert.Equal(theirs.Hash, Globals.LastBlock.Hash);
        }

        /// <summary>
        /// The chain went on while the elector whose turn it is was asked for its branch, or for its block once more just before this node goes back: it does
        /// not leave the new block for it, and signs no election for the one before. When it was <paramref name="higher"/> before, that block opens no new
        /// wait and the election goes on. It did not fail to go over then, so nothing else moves it in the rest of the turn.
        /// </summary>
        [Theory]
        [InlineData(1, true, false)]
        [InlineData(2, true, false)]
        [InlineData(1, false, false)]
        [InlineData(1, true, true)]
        [InlineData(1, false, true)]
        public async Task AChainThatWentOnMeanwhile_IsNotLeft(int request, bool given, bool higher)
        {
            var (mine, theirs) = await Split();
            var next = Above(mine, 830);
            if (higher) VreeElection.NoteReached(new Block { Height = 712, Hash = Hex(712) }, TimeUtil.GetTime() - 610);
            TurnOf(8);
            var began = ElectorTurns.Now();
            var before = StateData.TimesTakenBack;
            var (surveyed, asked, tookNext) = (false, 0, false);
            await WithSeats(async _ =>
            {
                Globals.HttpClientFactory = new ClientsOf(NodeHttp.PeerHandlerForTests!);
                VreeService.HttpGet = _priorVree.Item2;
                await VreeService.RunSurveyAsync(VreeService.CurrentView()!);
                surveyed = true;                                                                     // which asks for the other block too
                await VreeService.TickAsync();
            }, (seat, path, _) =>
            {
                if (path == "Health") return JsonConvert.SerializeObject(new { Height = 701, TipHash = seat == 8 ? theirs.Hash : mine.Hash, Casting = seat < 5 });
                if (path != "GetBlock/701" || seat != 8) return "0";
                if (surveyed && ++asked == request) tookNext = Task.Run(() => Takes(next)).GetAwaiter().GetResult().Taken;
                return given || !surveyed ? JsonConvert.SerializeObject(theirs) : "0";
            });
            Assert.Equal((true, next.Hash, before), (tookNext, Globals.LastBlock.Hash, StateData.TimesTakenBack));
            Assert.Equal(0, VreeService.LastSignedForTests);
            ElectorTurns.Now = () => began + ElectorTurns.BeginSeconds;
            Assert.Equal(higher, ElectorTurns.Decide());
        }

        /// <summary>Whose turn comes when depends on the seed of the election, so nobody can pick an address or a moment for it far ahead.</summary>
        [Fact]
        public void TheOrderOfTheTurns_IsDrawnFromTheSeed()
        {
            var electors = Enumerable.Range(0, 7).Select(i => $"elector{i}").ToList();
            var orders = Enumerable.Range(0, 200).Select(t => (One: ElectorTurns.OrderIn(t, "one", electors)[0], Two: ElectorTurns.OrderIn(t, "two", electors)[0])).ToList();
            Assert.InRange(orders.Count(o => o.One == o.Two), 1, 70);
            Assert.Equal(7, orders.Select(o => o.One).Distinct().Count());
        }

        // ── The maintenance hold ────────────────────────────────────────────────────────────────────────────

        /// <summary>A record the committee in office signed on top of what this node holds, and no block carries.</summary>
        private static void Pending(string changeType, long effective, int holdSeconds = 3_600)
        {
            var head = CasterMembershipStore.GetCurrent()!;
            var record = new CasterMembershipRecord
            {
                RecordSeq = head.RecordSeq + 1, EffectiveFromHeight = effective, PrevRecordHash = head.RecordHash, ChangeType = changeType,
                HoldSeconds = changeType == VreeElection.MaintenanceHoldChangeType ? holdSeconds : 0, Casters = head.Casters,
            };
            record.RecordHash = CasterMembershipStore.ComputeRecordHash(record);
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>("rsrv_caster_membership").Upsert(record.RecordSeq, record);
            CasterMembershipStore.InvalidateCache();
        }

        /// <summary>
        /// The committee announced a hold of an hour, and it is over. A second block for the same height, certified just now, begins no hold anew.
        /// </summary>
        [Fact]
        public async Task ASecondBlockMadeNow_DoesNotBeginTheHoldAgain()
        {
            var (mine, _) = await Split(3_500);
            Pending(VreeElection.MaintenanceHoldChangeType, 702);
            string Asked()
            {
                VreeService.NoteSurveyForTests(Globals.LastBlock.Hash, committeeUnreachable: false);
                return VreeService.AnswerSignature(701, 0).Refusal;
            }
            foreach (var (stood, refusal) in new[] { (3_500, "rule 4: a maintenance hold is active"), (3_610, "") })
            {
                Globals.LastBlock.Timestamp = TimeUtil.GetTime() - stood;
                Stands(stood);
                Assert.Equal(refusal, Asked());
            }
            var fresh = Above(BlockchainData.GetBlockByHeight(700)!, 5);
            Assert.True(await ForkRecoveryUtility.DeepReorgAsync(701, fresh.Hash, "", "Test", fresh, download: false));
            Assert.NotEqual(mine.Hash, Globals.LastBlock.Hash);
            Assert.Equal("", Asked());
        }

        // ── Collecting the first rung ───────────────────────────────────────────────────────────────────────

        private static FieldInfo VreeField(string name) => typeof(VreeService).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!;

        /// <summary>The seats as nodes of their own, each with its own survey: one can find a seat down that another finds up.</summary>
        private sealed class OwnSurveys : DelegatingHandler
        {
            private readonly List<Seat> _seats;
            private readonly SemaphoreSlim _one = new(1);
            private readonly Func<int, int, string, string, string?> _instead;
            public readonly Dictionary<int, object?> Surveys = new();
            public OwnSurveys(List<Seat> seats, HttpMessageHandler host, Func<int, int, string, string, string?> instead) : base(host) => (_seats, _instead) = (seats, instead);

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var seat = Enumerable.Range(0, _seats.Count).First(i => AddressOf(i) == request.RequestUri!.Host);
                await _one.WaitAsync(cancel);
                var (key, address, survey) = (VreeService.LocalKey, Globals.ValidatorAddress, VreeField("_survey").GetValue(null));
                try
                {
                    if (_instead(_seats.FindIndex(s => s.Address == address), seat, request.RequestUri!.AbsolutePath.Replace("/valapi/validator/", ""), request.RequestUri.Query) is { } answer)
                        return answer.Length == 0 ? throw new HttpRequestException("no answer") : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) };
                    var s = _seats[seat];
                    (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (s.Address, s.Key, s.Pub), s.Address);
                    VreeField("_survey").SetValue(null, Surveys.GetValueOrDefault(seat));
                    return await base.SendAsync(request, cancel);
                }
                finally
                {
                    (VreeService.LocalKey, Globals.ValidatorAddress) = (key, address);
                    VreeField("_survey").SetValue(null, survey);
                    _one.Release();
                }
            }
        }

        /// <summary>
        /// Every elector but those of <paramref name="silent"/> surveys and then takes its turn of the loop, every ten seconds of the stall from
        /// <paramref name="from"/> on. <paramref name="up"/>: whether a seat answers an asker. Those of <paramref name="silent"/> sign and collect nothing.
        /// With <paramref name="sayDown"/> they say they found that one down. How long the stall lasted when an election was ratified, null when none was within two minutes.
        /// </summary>
        private async Task<long?> RatifiedAt(long from, Func<int, int, bool> up, HashSet<int> silent, string? sayDown = null)
        {
            var before = CasterMembershipStore.GetCurrent()!.RecordHash;
            using var host = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            using var nodes = new OwnSurveys(_seats, host.CreateHandler(), (asker, seat, path, query) =>
                path == "Health" ? (up(asker, seat) ? JsonConvert.SerializeObject(new { Globals.LastBlock.Height, TipHash = Globals.LastBlock.Hash, Casting = seat < 5 }) : "")
                : path.StartsWith("GetElectionSignature/") ? (!silent.Contains(seat) ? null : sayDown == null ? "" : ReportsDown(_seats[seat], path, query, sayDown)) : "0");
            var (handler, factory, get, key, address) = (NodeHttp.PeerHandlerForTests, Globals.HttpClientFactory, VreeService.HttpGet, VreeService.LocalKey, Globals.ValidatorAddress);
            (NodeHttp.PeerHandlerForTests, Globals.HttpClientFactory, VreeService.HttpGet) = (nodes, new ClientsOf(nodes), _priorVree.Item2);
            try
            {
                for (var age = from; age < from + 120; age += 10)
                {
                    Globals.LastBlock.Timestamp = TimeUtil.GetTime() - age;
                    Stands(age);
                    if (age > from) AskedEarlier(10);
                    foreach (var pass in new[] { "survey", "tick" })
                        foreach (var i in Enumerable.Range(5, _seats.Count - 5).Where(i => !silent.Contains(i)))
                        {
                            var s = _seats[i];
                            (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (s.Address, s.Key, s.Pub), s.Address);
                            VreeField("_survey").SetValue(null, nodes.Surveys.GetValueOrDefault(i));
                            if (pass == "survey")
                            {
                                await VreeService.RunSurveyAsync(VreeService.CurrentView()!);
                                nodes.Surveys[i] = VreeField("_survey").GetValue(null);
                                continue;
                            }
                            await VreeService.TickAsync();
                            if (CasterMembershipStore.GetCurrent()!.RecordHash != before) return age;
                        }
                }
                return null;
            }
            finally { (NodeHttp.PeerHandlerForTests, Globals.HttpClientFactory, VreeService.HttpGet, VreeService.LocalKey, Globals.ValidatorAddress) = (handler, factory, get, key, address); }
        }

        /// <summary>
        /// A committee stopped and says it is casting, so nobody signs before ten minutes. Five electors, one of them off: no later rung can be filled, and
        /// rung 0 has a member that is down. It is collected all the same, and its other four begin. Also when the committee signed another record
        /// before it stopped, which no block carries.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData(VreeElection.MaintenanceHoldChangeType)]
        [InlineData("Demotion")]
        public async Task WithOneOfFiveElectorsOff_ACommitteeThatStops_IsReplaced(string? pending)
        {
            await NetworkThatEndsTerms();
            Globals.VreeRungReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest);
            if (pending != null) Pending(pending, 701, holdSeconds: 60);
            Assert.InRange(await RatifiedAt(610, (_, seat) => seat != 8, new() { 8 }) ?? -1, 610, 660);
            Assert.Equal((VreeElection.EmergencyElectionChangeType, 0), (CasterMembershipStore.GetCurrent()!.ChangeType, CasterMembershipStore.GetCurrent()!.Rung));
        }

        /// <summary>
        /// Twelve electors, three of them against the election, one of those in the first five of the ranking. Whomever that one answers, a committee is
        /// ratified within a minute: a later rung when enough find it down, rung 0 when they do not agree. Either one, whoever is first, when enough find it down only by the word of the three.
        /// </summary>
        [Theory]
        [InlineData("everyone", true)]
        [InlineData("nobody", false)]
        [InlineData("all but the members of rung 0", true)]
        [InlineData("four honest electors, and all three say it is down", null)]
        public async Task WhomeverAMemberOfTheFirstRungAnswers_ACommitteeThatStops_IsReplaced(string answers, bool? rung0)
        {
            await NetworkThatEndsTerms(seats: 17);
            Globals.VreeRungReplaceHeight = Start;
            await RunCommittee(700, _ => _seats, Honest);
            TipMade(610);
            Stands(610);
            var ranked = VreeService.CurrentView()!.Epoch.Ranked;
            Assert.Equal((12, 8), (ranked.Count, VreeService.CurrentView()!.Epoch.RatifyNeeded));
            int Place(int rank) => _seats.FindIndex(s => s.Address == ranked[rank]);
            var (one, against) = (Place(2), new HashSet<int> { Place(2), Place(7), Place(9) });
            var first = Enumerable.Range(0, 5).Select(Place).ToHashSet();
            var four = new[] { 0, 1, 5, 6 }.Select(Place).ToHashSet();
            var at = await RatifiedAt(610, (asker, seat) => seat != one || answers == "everyone" || (answers.StartsWith("all but") && !first.Contains(asker)) || (answers.StartsWith("four") && four.Contains(asker)), against,
                sayDown: answers.StartsWith("four") ? ranked[2] : null);
            _output.WriteLine($"answers {answers}: ratified at {at}, rung {CasterMembershipStore.GetCurrent()!.Rung}");
            Assert.InRange(at ?? -1, 610, 660);
            Assert.Equal((VreeElection.EmergencyElectionChangeType, rung0 ?? CasterMembershipStore.GetCurrent()!.Rung == 0), (CasterMembershipStore.GetCurrent()!.ChangeType, CasterMembershipStore.GetCurrent()!.Rung == 0));
        }
    }
}
