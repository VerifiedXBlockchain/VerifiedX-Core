using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>Electors with records of their own (<see cref="OwnNode"/>): the next committee's election at the end of a term, and several rungs of one election.</summary>
    public partial class SeatRollCallTests
    {
        /// <summary>
        /// The network in the last blocks of a term, each seat a node of its own. With <paramref name="ratified"/> the next committee is elected for 1,212, and every node holds that.
        /// A node says that it casts when it holds an election that seats it for the next block.
        /// </summary>
        private async Task<CasterMembershipRecord?> AtTheEndOfATerm(bool ratified = true, int seats = 20)
        {
            await NetworkThatEndsTerms(seats: seats);
            Globals.VreeRungReplaceHeight = Globals.MembershipUncarriedReplaceHeight = Start;
            DbContext.DB_BtcAttest.GetCollection<CommitteeSeedRow>(CommitteeSeed.Collection).Upsert(new CommitteeSeedRow { TermStartHeight = 1_200, CommittedAtHeight = 1, BitcoinHeight = 1, Seed = Hex(77), SeedFixedAtHeight = 1_140 });
            await RunCommittee(1_150, _ => _seats, Honest);
            TipMade(12);
            EachItsOwn(12);
            _casts = seat => _own[seat].Records.Any(r => VreeElection.IsElectionRecord(r) && r.EffectiveFromHeight == Globals.LastBlock.Height + 1 && r.Casters.Any(c => c.Address == _seats[seat].Address));
            if (!ratified) return null;
            var rotation = (await NextElected(12, 12))!.Value.Record;
            Assert.Equal((VreeElection.ScheduledRotationChangeType, 1_212L), (rotation.ChangeType, rotation.EffectiveFromHeight));
            await NextElected(32, 32);
            Assert.All(HeldBy(Enumerable.Range(5, seats - 5), rotation.RecordSeq), held => Assert.Equal(rotation.RecordHash, held!.RecordHash));
            for (var i = 0; i < 5; i++) _own[i].Records = _own[5].Records.ToList();
            Become(_own[5]);
            return rotation;
        }

        /// <summary>The chain stands at a tip taken <paramref name="stood"/> seconds ago, which no node has surveyed yet.</summary>
        private void StandsFor(long stood)
        {
            foreach (var node in _own.Values) node.Survey = null;
            _stood = 0;
            StoodFor(stood);
        }

        /// <summary>What <paramref name="replaced"/> gives for this rung, with the signatures of as many electors as it needs.</summary>
        private CasterMembershipRecord Ratified(int rung, List<string>? replaced = null)
        {
            var view = VreeService.CurrentView()!;
            var record = view.Build(rung, replaced);
            var payload = CasterMembershipStore.CanonicalPayload(record);
            record.Signatures = Outside.OrderBy(s => s.Address, StringComparer.Ordinal).Take(view.Epoch.RatifyNeeded).Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(payload, s.Key, s.Pub) }).ToList();
            return record;
        }

        private async Task Announce(CasterMembershipRecord record, IEnumerable<int> to)
        {
            using var host = new Microsoft.AspNetCore.TestHost.TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            foreach (var seat in to) _announced.Enqueue((seat, JsonConvert.SerializeObject(record)));
            await Deliver(host, _ => true);
        }

        /// <summary>
        /// The next committee does not get into office at the end of the term: the last one made the block of the handover without it, it was not elected in time,
        /// or the last one stopped in between, also where the election would be for the next block and too few were there to ratify it. The electors restart, so they
        /// know of the election only what they hold. Five others, without the first of the ranking, are elected as soon as the chain stood long enough. When they
        /// never begin, others are elected again.
        /// </summary>
        [Theory]
        [InlineData("the last committee made the block of the handover", true, 1_212, 310)]
        [InlineData("it was not elected in time", false, 1_212, 310)]
        [InlineData("the last committee stopped before it", true, 1_204, 310)]
        [InlineData("too few were there when the last committee stopped right before it", false, 1_211, 430)]
        public async Task ANextCommitteeThatDoesNotGetIntoOffice_IsReplaced(string because, bool ratified, long tip, long stood)
        {
            _output.WriteLine(because);
            await AtTheEndOfATerm(ratified);
            var ranked = VreeService.CurrentView()!.Epoch.Ranked;
            await RunCommittee(Math.Min(tip, 1_211), _ => _seats, Honest);
            if (tip == 1_212) await TheLastBlockOfTheTerm();
            foreach (var node in _own.Values) foreach (var seen in node.Seen.Values) seen.Clear();
            StandsFor(stood);
            Assert.Equal((tip, true), (Globals.LastBlock.Height, VreeService.CurrentView()!.IsRotation));
            var next = await NextElected(stood, stood + 230);
            Assert.True(next != null, "nobody was elected");
            var record = next!.Value.Record;
            Assert.Equal((VreeElection.ScheduledRotationChangeType, tip + 1), (record.ChangeType, record.EffectiveFromHeight));
            Assert.Equal(ranked.Skip(1).Take(5).OrderBy(a => a), Seated(record));
            var after = (await ReplacedAfter(next.Value)).Record;
            Assert.Empty(Seated(after).Intersect(Seated(record)));
            await At(Place(ranked, 7), async () => Assert.Equal((true, after.RecordHash), ((await Takes(RealBlock(MembersOf(after), after))).Taken, CasterMembershipStore.GetCurrent()!.RecordHash)));
        }

        /// <summary>The committee in office makes the block of the handover itself, at 1,212, and every node follows it.</summary>
        private async Task TheLastBlockOfTheTerm()
        {
            TipMade(700);
            var (taken, step) = await Takes(RealBlock(Office, made: TimeUtil.GetTime() - 650));
            Assert.True(taken, step);
            foreach (var i in _own.Keys.ToList()) await At(i, () => { MembershipChain.AfterCommit(Globals.LastBlock); return Task.CompletedTask; });
        }

        /// <summary>
        /// Nine or ten electors with three of them off, and nobody was elected before the handover, or five were long ago and the chain went on without them. There are only as many to take a place as there are more than five:
        /// those take the places of the ones that are off, and the five elected are all there.
        /// </summary>
        [Theory]
        [InlineData(false, 9, 4, "1,2,3,7,8")]
        [InlineData(false, 10, 5, "1,2,3,4,8")]
        [InlineData(true, 10, 5, "1,2,3,4,8")]
        public async Task AmongFewElectors_TheOnesThatAreOff_AreReplaced(bool ratified, int electors, int firstOff, string elected)
        {
            await AtTheEndOfATerm(ratified, seats: electors + 5);
            var ranked = VreeService.CurrentView()!.Epoch.Ranked;
            Assert.Equal(electors, ranked.Count);
            await RunCommittee(1_211, _ => _seats, Honest);
            await TheLastBlockOfTheTerm();
            _off.UnionWith(Enumerable.Range(firstOff, 3).Select(rank => Place(ranked, rank)));
            StandsFor(310);
            foreach (var rung in _own.Values.SelectMany(n => n.Seen["_ratifiedNoted"]).Select(e => e.Value!)) rung.GetType().GetProperty("At")!.SetValue(rung, TimeUtil.GetTime() - 1_000);
            var next = await NextElected(610, 700);
            Assert.Equal(elected, string.Join(",", next?.Record.Casters.Select(c => ranked.IndexOf(c.Address)).OrderBy(r => r) ?? Enumerable.Empty<int>()));
        }

        /// <summary>
        /// Five electors, the next committee, hold its election. The last committee stands still, they elect themselves there, over that election, and then the last committee goes on.
        /// They have no other copy, so they collect it again before the handover.
        /// </summary>
        [Fact]
        public async Task AnElectionTheChainMadeThemLose_IsCollectedAgain()
        {
            var rotation = (await AtTheEndOfATerm(seats: 10))!;
            await RunCommittee(1_160, _ => _seats, Honest);
            TipMade(310);
            StandsFor(310);
            var elected = (await NextElected(310, 540))!.Value.Record;
            Assert.Equal((VreeElection.EmergencyElectionChangeType, rotation.RecordSeq), (elected.ChangeType, elected.RecordSeq));
            await NextElected(560, 560);
            var (taken, step) = await Takes(RealBlock(Office, made: TimeUtil.GetTime() - 5));
            Assert.True(taken, step);
            foreach (var i in _own.Keys.ToList()) await At(i, () => { MembershipChain.AfterCommit(Globals.LastBlock); return Task.CompletedTask; });
            foreach (var node in _own.Values) node.Records.RemoveAll(r => r.RecordHash == rotation.RecordHash);                 // the last committee has it no more, or gives it to nobody
            Assert.All(HeldBy(Enumerable.Range(5, 5), rotation.RecordSeq), Assert.Null);
            StandsFor(200);                                                                            // the wait after the election at 1,160 is over
            await NextElected(200, 240);
            Assert.All(HeldBy(Enumerable.Range(5, 5), rotation.RecordSeq), held => Assert.Equal(rotation.RecordHash, held?.RecordHash));
        }

        /// <summary>
        /// Nobody elected the next committee in time, and the last one stopped at 1,204. Another is elected there, and the last one goes on without it, up to 1,211. The electors come
        /// back when the chain stood there for more than six minutes: nobody collects the first rung any more, and what they saw elected for 1,205 is no committee for 1,212.
        /// </summary>
        [Fact]
        public async Task ARungForAnEarlierBlock_KeepsNobodyFromBeingElected()
        {
            await AtTheEndOfATerm(ratified: false);
            var ranked = VreeService.CurrentView()!.Epoch.Ranked;
            await RunCommittee(1_204, _ => _seats, Honest);
            StandsFor(365);
            var before = (await NextElected(365, 540))!.Value;
            Assert.Equal(1_205, before.Record.EffectiveFromHeight);
            await NextElected(before.At + 20, before.At + 20);
            async Task Follow() { foreach (var i in _own.Keys.ToList()) await At(i, () => { MembershipChain.AfterCommit(Globals.LastBlock); return Task.CompletedTask; }); }
            var (taken, step) = await Takes(RealBlock(Office, made: TimeUtil.GetTime() - 5));
            Assert.True(taken, step);
            await Follow();
            await RunCommittee(1_211, _ => _seats, Honest);
            await Follow();
            Assert.All(HeldBy(Enumerable.Range(5, 15), before.Record.RecordSeq), Assert.Null);
            StandsFor(430);
            var next = await NextElected(430, 660);
            Assert.True(next != null, "nobody was elected");
            Assert.Equal((1_212L, true), (next!.Value.Record.EffectiveFromHeight, Seated(next.Value.Record).SequenceEqual(ranked.Skip(1).Take(5).OrderBy(a => a))));
        }

        /// <summary>
        /// The first five are off when the chain stops, and the next five are elected: every node holds that rung. Three of those never cast, and the first five come back. No later
        /// rung can replace anybody of the first five then, so these are elected, though they hold the later rung.
        /// </summary>
        [Fact]
        public async Task TheFirstFive_AreElected_WhenTheyComeBackAndALaterRungNeverBegins()
        {
            var ranked = await StoppedCommittee();
            _off.UnionWith(Enumerable.Range(0, 5).Select(rank => Place(ranked, rank)));
            var never = Enumerable.Range(5, 3).Select(rank => Place(ranked, rank)).ToHashSet();
            _casts = seat => !never.Contains(seat);
            var (later, at) = (await NextElected(610, 900))!.Value;
            Assert.Equal(ranked.Skip(5).Take(5).OrderBy(a => a), Seated(later));
            _off.Clear();
            Assert.Null(await NextElected(at + 20, at + 40));
            Assert.All(HeldBy(Enumerable.Range(5, 15), later.RecordSeq), held => Assert.Equal(later.RecordHash, held!.RecordHash));
            var first = await NextElected(at + 200, at + 300);
            Assert.True(first != null, "nobody was elected");
            Assert.Equal((0, true), (first!.Value.Record.Rung, Seated(first.Value.Record).SequenceEqual(ranked.Take(5).OrderBy(a => a))));
        }

        /// <summary>
        /// The next five were elected while the first five were off, and never begin; the first five came back and were elected after them. When the time of the next five is up,
        /// the first five still have the rest of their own ten minutes: nobody takes the place of any of them. After that others are elected.
        /// </summary>
        [Fact]
        public async Task TheFirstFive_KeepTheirTenMinutes_WhenTheTimeOfThoseElectedBeforeThemIsUp()
        {
            var ranked = await StoppedCommittee();
            _off.UnionWith(Enumerable.Range(0, 5).Select(rank => Place(ranked, rank)));
            var before = (await NextElected(610, 900))!.Value;
            Assert.Equal(ranked.Skip(5).Take(5).OrderBy(a => a), Seated(before.Record));
            _off.Clear();
            var never = Enumerable.Range(5, 3).Select(rank => Place(ranked, rank)).ToHashSet();
            _casts = seat => !never.Contains(seat);
            Assert.Null(await NextElected(before.At + 20, before.At + 20));
            var first = (await NextElected(before.At + 200, before.At + 300))!.Value;
            Assert.Equal(ranked.Take(5).OrderBy(a => a), Seated(first.Record));
            foreach (var (from, to) in new[] { (before.At + 610, before.At + 690), (first.At + 540, first.At + 580) })
            {
                var early = await NextElected(from, to);
                Assert.True(early == null, $"those elected at {first.At} were replaced at {early?.At} by {string.Join(",", early?.Record.Casters.Select(c => ranked.IndexOf(c.Address)) ?? Array.Empty<int>())}");
            }
            var next = await NextElected(first.At + 610, first.At + 700);
            Assert.True(next != null, "nobody was elected");
            Assert.Equal(ranked.Skip(10).Take(5).OrderBy(a => a), Seated(next!.Value.Record));
        }

        /// <summary>
        /// Twelve electors. The first five never begin, nor do the next five. Right before the time of those is up, a rung is shown that was ratified before and seats the first of the
        /// ranking. It gives that one no more time: the first five had theirs, and others are elected.
        /// </summary>
        [Fact]
        public async Task ARungShownLate_KeepsNobodyFromReplacingTheFirst()
        {
            var ranked = await StoppedCommittee(12, 610);
            var first = (await NextElected(610, 700))!.Value;
            Assert.Equal(ranked.Take(5).OrderBy(a => a), Seated(first.Record));
            var later = await ReplacedAfter(first);
            Assert.Equal(ranked.Skip(5).Take(5).OrderBy(a => a), Seated(later.Record));
            StoodFor(later.At + 560);
            var kept = Ratified(2, ranked.Skip(3).Take(2).ToList());
            Assert.Contains(ranked[0], Seated(kept));
            await Announce(kept, Enumerable.Range(5, 12));
            Assert.All(Enumerable.Range(5, 12), seat => Assert.Contains(_own[seat].Seen["_ratifiedNoted"], e => string.Equals((string)e.Key, kept.RecordHash, StringComparison.OrdinalIgnoreCase)));
            var next = await NextElected(later.At + 610, later.At + 700);
            Assert.True(next != null, "nobody was elected");
            Assert.Equal(new[] { 1, 2, 3, 4, 10 }.Select(rank => ranked[rank]).OrderBy(a => a), Seated(next!.Value.Record));
        }

        /// <summary>
        /// Nine electors, and three of them are elected twice, say that they cast and never begin. The first two are off when the first five are elected, so a later rung replaces them.
        /// They are back soon after, when two of the first five hold the one rung and two the other, or after both committees had their time, when more were elected in vain than the
        /// others can take the place of. A committee with three members that are there, honest and hold its election comes all the same.
        /// </summary>
        [Theory]
        [InlineData(9, 240)]
        [InlineData(9, 900)]
        public async Task AmongFewElectors_ACommitteeBegins_WhenThoseThatWereOffAreBack(int electors, int back)
        {
            var ranked = await StoppedCommittee(electors, 310);
            var (absent, never) = (new[] { 0, 1 }.Select(rank => Place(ranked, rank)).ToList(), new[] { 4, 5, 6 }.Select(rank => Place(ranked, rank)).ToHashSet());
            IEnumerable<CasterMembershipRecord> ElectedBy(int seat) => _own[seat].Records.Where(r => VreeElection.ElectionNotStarted(r, Globals.LastBlock.Height) && r.Casters.Any(c => c.Address == _seats[seat].Address));
            _casts = seat => never.Contains(seat) || ElectedBy(seat).Any();
            _off.UnionWith(absent);
            var at = 310;
            for (; at <= 310 + 1_500; at += 30)
            {
                if (at >= 310 + back) _off.Clear();
                await NextElected(at, at);
                if (ranked.Select((_, rank) => Place(ranked, rank)).Where(seat => !_off.Contains(seat) && !never.Contains(seat)).SelectMany(ElectedBy).GroupBy(r => r.RecordHash).Any(g => g.Count() >= 3)) break;
            }
            Assert.True(at <= 310 + 1_500, "no committee can begin");
        }

        /// <summary>
        /// Ten electors are all there, and everybody had a turn, but none of those elected ever began. Nobody of the first five was in the last election then: the first of them makes
        /// room, and others are elected still. When it is the turn of the same five again, they are elected again, though they hold their first election still.
        /// </summary>
        [Fact]
        public async Task WhenEverybodyHadATurn_OthersAreElectedStill()
        {
            var ranked = await StoppedCommittee(10, 610);
            var elected = (await NextElected(610, 700))!.Value;
            var turns = new[] { "0,1,2,3,4", "5,6,7,8,9", "1,2,3,4,9", "0,5,6,7,8", "1,2,3,4,9" };
            for (var turn = 0; ; turn++)
            {
                Assert.Equal(turns[turn], string.Join(",", elected.Record.Casters.Select(c => ranked.IndexOf(c.Address)).OrderBy(r => r)));
                if (turn == turns.Length - 1) break;
                elected = await ReplacedAfter(elected);
            }
        }

        /// <summary>
        /// The first five are off when the chain stops, and the next five are elected and never begin. The first five see that, go off once more, and are back when the time of those is
        /// up. The collectors of the later rungs that are open then collect nothing, so the first five are elected: they had no turn yet.
        /// </summary>
        [Fact]
        public async Task TheFirstFiveHaveATurn_WhenThoseOfALaterRungCollectNothing()
        {
            var ranked = await StoppedCommittee();
            var first = Enumerable.Range(0, 5).Select(rank => Place(ranked, rank)).ToList();
            _off.UnionWith(first);
            var elected = (await NextElected(610, 700))!.Value;
            Assert.Equal(ranked.Skip(5).Take(5).OrderBy(a => a), Seated(elected.Record));
            _off.Clear();
            Assert.Null(await NextElected(elected.At + 20, elected.At + 20));
            _off.UnionWith(first);
            Assert.Null(await NextElected(elected.At + 500, elected.At + 500));
            _off.Clear();
            var open = VreeElection.ClockRungAt(elected.At + 640, rotation: false);
            var next = await NextElected(elected.At + 640, elected.At + 740, silent: Enumerable.Range(open - 1, 4).Select(rung => _seats.FindIndex(s => s.Address == VreeElection.CollectorOf(ranked, rung))).ToArray());
            Assert.True(next != null, "nobody was elected");
            Assert.Equal((0, true), (next!.Value.Record.Rung, Seated(next.Value.Record).SequenceEqual(ranked.Take(5).OrderBy(a => a))));
        }

        /// <summary>
        /// The last committee stops at 1,211, right before the handover, and too few are there to elect the next one until nobody collects its first rung any more. Ten electors, the first three
        /// off: the five after them are elected and never begin, nor do the last five. The first three come back when the time of those is up. None of the first five is off then, and none
        /// was in the last election: others are elected all the same.
        /// </summary>
        [Fact]
        public async Task RightBeforeTheHandover_OthersAreElected_WhenTheFirstFiveAreAllThere()
        {
            await AtTheEndOfATerm(ratified: false, seats: 15);
            var ranked = VreeService.CurrentView()!.Epoch.Ranked;
            await RunCommittee(1_211, _ => _seats, Honest);
            _off.UnionWith(Enumerable.Range(0, 3).Select(rank => Place(ranked, rank)));
            StandsFor(430);
            var elected = (await NextElected(430, 540))!.Value;
            Assert.Equal(ranked.Skip(3).Take(5).OrderBy(a => a), Seated(elected.Record));
            elected = await ReplacedAfter(elected);
            Assert.Equal(ranked.Skip(5).OrderBy(a => a), Seated(elected.Record));
            Assert.Null(await NextElected(elected.At + 500, elected.At + 500));
            _off.Clear();
            var next = await NextElected(elected.At + 610, elected.At + 700);
            Assert.True(next != null, "nobody was elected");
            Assert.Equal(new[] { 1, 2, 3, 4, 9 }, next!.Value.Record.Casters.Select(c => ranked.IndexOf(c.Address)).OrderBy(r => r));
        }

        /// <summary>Every elector restarts after five were elected, and knows of them only by the election it holds. They never begin, and others are elected ten minutes after the restart.</summary>
        [Fact]
        public async Task ThoseElectedBeforeEveryElectorRestarted_AreReplaced()
        {
            await StoppedCommittee();
            var elected = (await NextElected(610, 610))!.Value;
            Assert.Null(await NextElected(630, 650));
            foreach (var node in _own.Values) foreach (var seen in node.Seen.Values) seen.Clear();
            Assert.Null(await NextElected(670, 670));
            Assert.Empty(Seated((await ReplacedAfter((elected.Record, 670))).Record).Intersect(Seated(elected.Record)));
        }

        /// <summary>
        /// The electors hold the next committee's election, the last committee stops before its term ends, and they elect another. That one sends them a block that is
        /// refused before anyone tells them of its election, and never begins. It is replaced as any other.
        /// </summary>
        [Fact]
        public async Task AnElectionFirstSeenInARefusedBlock_IsReplaced_WhenItNeverBegins()
        {
            await AtTheEndOfATerm();
            await RunCommittee(1_160, _ => _seats, Honest);
            StandsFor(610);
            var elected = (await NextElected(610, 700, told: _ => false))!.Value;
            var members = MembersOf(elected.Record);
            var outsiders = Enumerable.Range(5, 15).Where(i => !members.Contains(_seats[i])).ToList();
            foreach (var i in outsiders)
                await At(i, async () =>
                {
                    var (taken, step) = await Takes(RealBlock(members, elected.Record, Globals.LastBlock.Timestamp - 100));
                    Assert.False(taken, step);
                    Assert.NotEqual(elected.Record.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
                });
            await Announce(elected.Record, Enumerable.Range(5, 15));
            Assert.Empty(Seated((await ReplacedAfter(elected)).Record).Intersect(Seated(elected.Record)));
        }

        /// <summary>An elector holds the next committee's election and saw another ratified for its tip, with no place in it. In the turn of an elector with another block there it stays.</summary>
        [Fact]
        public async Task AnElectorThatHoldsTheNextCommittee_StaysOnTheTipOfTheElectionItSaw()
        {
            var rotation = (await AtTheEndOfATerm())!;
            await RunCommittee(1_160, _ => _seats, Honest, t => { if (t > 1_155) Snapshots(t); });
            TipMade(900);
            var (mine, theirs) = (Certified(850), Certified(845));
            Assert.True((await Takes(mine)).Taken);
            Stands(610);
            Assert.False(VreeService.CurrentView()!.IsRotation);
            var elected = Ratified(0);
            var self = Outside.First(s => !MembersOf(elected).Contains(s));
            (VreeService.LocalKey, Globals.ValidatorAddress) = (() => (self.Address, self.Key, self.Pub), self.Address);
            Assert.False(CasterMembershipStore.TryAppend(elected, out _));
            Assert.Equal(rotation.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
            StoodForHere(200);                                                                         // nobody signs another rung for three minutes; this is about what comes after
            var other = Enumerable.Range(5, 15).First(i => _seats[i] != self);
            TurnOf(other);
            await Turn(new() { [other] = new Shown(1_161, theirs.Hash) }, new[] { theirs });
            Assert.Equal(mine.Hash, Globals.LastBlock.Hash);
        }

        /// <summary>What this node saw ratified it saw <paramref name="seconds"/> earlier.</summary>
        private static void StoodForHere(long seconds)
        {
            var seen = SeenHere("_ratifiedSeen");
            foreach (var key in seen.Keys.Cast<object>().ToList()) seen[key] = (long)seen[key]! - seconds;
        }

        /// <summary>
        /// Three of the next committee sign a demotion over its election before the term ends. The committee in office keeps its seats until then, and the next one
        /// takes over at the handover.
        /// </summary>
        [Fact]
        public async Task ADemotionSignedOverAWaitingElection_ChangesNoSeatBeforeTheHandover()
        {
            var rotation = (await AtTheEndOfATerm())!;
            Assert.True(CasterMembershipStore.TryAppend(SignedOver(rotation, "Demotion", 1_213, MembersOf(rotation).Take(3), without: 1), out var why), why);
            var (address, caster, casters) = (Globals.ValidatorAddress, Globals.IsBlockCaster, Globals.BlockCasters);
            try
            {
                (Globals.ValidatorAddress, Globals.IsBlockCaster) = (Office[0].Address, true);
                Assert.Equal(Office.Select(s => s.Address).OrderBy(a => a), Seated(CasterMembershipStore.GetSeatRecord()!));
                Assert.False(await CasterDiscoveryService.PerformEvictionAwarenessCheckAsync());
                (Globals.ValidatorAddress, Globals.IsBlockCaster) = (address, caster);
                await RunCommittee(1_211, _ => _seats, Honest);
                VreeService.ReconcileWhenRotationTakesOver();
                Assert.Equal(Seated(rotation), Globals.BlockCasters.Select(c => c.ValidatorAddress!).OrderBy(a => a));
            }
            finally { (Globals.ValidatorAddress, Globals.IsBlockCaster, Globals.BlockCasters) = (address, caster, casters); }
        }

        /// <summary>
        /// The first five never begin. The next five are ratified for several rungs at once, and those are shown one after the other, the lower ones again too. Their members go
        /// to a higher rung only, and the electors wait for these five once: they elect others when the time is up.
        /// </summary>
        [Fact]
        public async Task RungsWithTheSameMembers_ShownOneByOne_AreWaitedForOnce()
        {
            var ranked = await StoppedCommittee();
            Assert.NotNull(await NextElected(610, 610));
            foreach (var at in new[] { 810, 1_110 }) await NextElected(at, at);
            var first = ranked.Take(5).ToList();
            StoodFor(1_240);
            var rungs = Enumerable.Range(6, 10).Select(rung => Ratified(rung, first)).ToList();
            var member = Place(ranked, 6);
            var held = new List<int>();
            foreach (var rung in rungs.Concat(rungs).Append(rungs[^1]).Append(rungs[0]).SkipLast(1).Prepend(rungs[1]))
            {
                await Announce(rung, new[] { member });
                held.Add(_own[member].Records.Single(r => r.RecordSeq == rung.RecordSeq).Rung);
            }
            Assert.Equal(held.OrderBy(r => r), held);
            Assert.Equal(15, held[^1]);

            var electors = Enumerable.Range(5, 15).ToList();
            foreach (var (rung, at) in new[] { (0, 1_240L), (1, 1_421), (2, 1_602), (3, 1_783) })
            {
                StoodFor(at);
                await Announce(rungs[rung], electors);
            }
            for (var from = 1_860L; await NextElected(from, 1_940) is { } next; from = next.At + 20)
                if (!Seated(next.Record).SequenceEqual(Seated(rungs[0])))
                {
                    Assert.Equal(ranked.Skip(10).Take(5).OrderBy(a => a), Seated(next.Record));
                    return;
                }
            throw new Xunit.Sdk.XunitException("nobody else was elected while the rungs were shown");
        }

        /// <summary>
        /// Everyone was told of the election. A node says so in its health, and nobody sends the record to one that does; an elector asks for its records again from
        /// the chain's on, but not when it holds a great many.
        /// </summary>
        [Fact]
        public async Task ARecordEveryoneHolds_IsNotSentAgain()
        {
            var ranked = await StoppedCommittee();
            var elected = (await NextElected(610, 610))!.Value;
            _sent = 0;
            Assert.Null(await NextElected(630, 650));
            Assert.Equal(0, _sent);
            Assert.Equal(15, _own.Values.Sum(n => n.Seen["_ratifiedNoted"].Count));
            await At(Place(ranked, 7), async () =>
            {
                Assert.Equal(elected.Record.RecordHash, (string)JObject.Parse(Answered<object>(Api().Health()).ToString()!)["ElectionHeld"]!);
                var (over, from, fetch) = (elected.Record, 0L, CasterDiscoveryService.FetchMembershipResponse);
                CasterDiscoveryService.FetchMembershipResponse = (_, since) => { from = since; return Task.FromResult<MembershipRecordResponse?>(null); };
                try
                {
                    foreach (var (holds, asked) in new[] { (1, elected.Record.RecordSeq - 1), (64, elected.Record.RecordSeq + 63) })
                    {
                        while (over.RecordSeq < elected.Record.RecordSeq + holds)
                            Assert.True(CasterMembershipStore.TryAppend(over = SignedOver(over, VreeElection.MaintenanceHoldChangeType, over.EffectiveFromHeight + 1, MembersOf(elected.Record).Take(3)), out var why), why);
                        await CasterDiscoveryService.FetchAndAdoptMembershipAsync(new() { AddressOf(6) }, reconcileWhenUnchanged: false);
                        Assert.Equal(asked, from);
                    }
                }
                finally { CasterDiscoveryService.FetchMembershipResponse = fetch; }
            });
        }
    }
}
