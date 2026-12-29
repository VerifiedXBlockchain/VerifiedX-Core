using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node with no arrival times of its own for a stall (it restarted, or was not following the chain while one peer
    /// reported a height far past it) reads the stall from block times alone, which three producers in a row can stamp short.
    /// That reading is undecided, never "never opened": a lone text is kept apart from the decided ones, in its elector's own
    /// share, and its second text pairs. A node with its own arrival times reads as before. Each elector keeps at
    /// most <see cref="EvidenceWatcher.MaxElectionRungsPerElector"/> rungs of an epoch; past that its texts are compared but
    /// not kept.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        /// <summary>
        /// A chain whose three blocks after the stall block are all stamped at the stall block's own time, as block validity
        /// allows, then two ordinary ones; returns the stall block's height. Elections are on from below it.
        /// </summary>
        private async Task<long> ThreeProducersStampTheStallShort(Action? beforeTheStallEnds = null)
        {
            await StartTheChain(3);
            var start = Tip;
            await Craft(Ordinary(16), ending: 30);
            var stall = Tip;
            beforeTheStallEnds?.Invoke();
            foreach (var gap in new[] { 0L, 0L, 0L, 1L, 1L }) _datedAfterParent.Enqueue(gap);
            await Advance(5);
            Assert.Equal(BlockchainData.GetBlockByHeight(stall)!.Timestamp, BlockchainData.GetBlockByHeight(stall + 3)!.Timestamp);
            EvidenceWatcher.ForgetForTests();
            ElectionsFrom(start + 10);
            return stall;
        }

        /// <summary>
        /// Three producers stamp the blocks after a stall at its start. A node that took those blocks itself, a moment apart,
        /// saw no stall and still refuses the lone text. After a restart (no arrival times) the same text is undecided: an
        /// elector's two conflicting texts for that rung are kept and paired, through the probe route, and lone texts of other
        /// electors are kept through the announce route and the membership pull.
        /// </summary>
        [Fact]
        public async Task AStallTheBlocksHide_IsUndecidedOnANodeWithNoArrivalTimes_AndAnElectorsTwoTextsPair()
        {
            var restore = SchemeTwo();
            var priorFetch = CasterDiscoveryService.FetchMembershipResponse;
            try
            {
                var stall = await ThreeProducersStampTheStallShort();
                var (culprit, announced, pulled) = (Signers[1], Signers[2], Signers[3]);
                var served = new List<CasterMembershipRecord>();
                CasterDiscoveryService.FetchMembershipResponse = (_, _) => Task.FromResult<MembershipRecordResponse?>(new MembershipRecordResponse { HeadSeq = served.Max(r => r.RecordSeq), Records = served.ToList() });
                await AsValidator(Signers[0], async () =>
                {
                    // Following the chain, this node took the stall block and the next a moment apart: no stall, refused as before.
                    Assert.NotNull(VreeElection.ArrivalAt(stall));
                    Assert.NotNull(VreeElection.ArrivalAt(stall + 1));
                    Assert.Contains($"did not stall at {stall}", VreeElection.NeverOpenedRefusal(Passing(stall + 1, 1, 0)));
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Equal(0, ElectionTextsOf(culprit));

                    // After a restart nothing says when the blocks came: the block times alone decide nothing against the text.
                    VreeElection.ForgetArrivalsFrom(0);   // as at a start (StartupService.SetLastBlock)
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(stall + 1, 1, 0), out _, out var undecided));
                    Assert.True(undecided);
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Equal(1, ElectionTextsOf(culprit));
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));

                    // Judged, so not adopted (a lone text does not ratify), but not refused as never opened.
                    var answer = Route().AnnounceMembershipRecord(SignedBy(Passing(stall + 1, 2, 0), announced)).Result;
                    Assert.DoesNotContain("stall", (answer as ObjectResult)?.Value as string ?? "");
                    Assert.Equal(1, ElectionTextsOf(announced));
                    served.Add(SignedBy(Passing(stall + 1, 3, 0), pulled));
                    await CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { "10.0.0.7" }, reconcileWhenUnchanged: false);
                    Assert.Equal(1, ElectionTextsOf(pulled));
                });
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(culprit, stall, 1).Evidence)), Tip + 1);
                Assert.True(ok, why);
            }
            finally { CasterDiscoveryService.FetchMembershipResponse = priorFetch; restore(); }
        }

        /// <summary>
        /// A node with one connected peer reporting the largest height the height poll accepts still notes when it takes
        /// blocks: the peer does not change its own reading. Three producers stamped the blocks after the stall block at its
        /// start, and this node took them a moment after it: it saw no stall, and refuses the lone text as a node without that
        /// peer does.
        /// </summary>
        [Fact]
        public async Task APeerReportingAHugeHeight_DoesNotChangeALiveNodesOwnReading()
        {
            var peer = "10.9.9.7";
            var restore = SchemeTwo();
            try
            {
                var stall = await ThreeProducersStampTheStallShort(() =>
                    Globals.Nodes[peer] = new NodeInfo { NodeIP = peer, NodeHeight = long.MaxValue - 1_000_000 });   // P2PClient's bound
                Assert.NotNull(VreeElection.ArrivalAt(stall));
                Assert.NotNull(VreeElection.ArrivalAt(stall + 1));
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    Assert.Contains($"did not stall at {stall}", VreeElection.NeverOpenedRefusal(Passing(stall + 1, 1, 0)));
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Equal(0, ElectionTextsOf(culprit));
                });
            }
            finally { Globals.Nodes.TryRemove(peer, out _); restore(); }
        }

        /// <summary>
        /// A live node with one connected peer reporting the largest height the height poll accepts took the stall block on
        /// time and the next two hours later; the producers after it stamped their blocks at the stall's start. It reads the
        /// stall it saw, not undecided: four electors' lone texts for the blocks the chain moved through are refused, and an
        /// elector's two texts for the stall's rung pair.
        /// </summary>
        [Fact]
        public async Task ALiveNodeWithALyingPeer_ReadsTheStallItSaw_AndPairsUnderAFlood()
        {
            const int flooded = 40;
            var peer = "10.9.9.6";
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16 + flooded), ending: StoodSeconds);
                var stall = Tip;
                Globals.Nodes[peer] = new NodeInfo { NodeIP = peer, NodeHeight = long.MaxValue - 1_000_000 };   // P2PClient's bound
                foreach (var gap in new[] { 0L, 0L, 0L, 1L, 1L }) _datedAfterParent.Enqueue(gap);
                await Advance(5);
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                var culprit = Signers[1];
                var fillers = new[] { Signers[2], Signers[3], Casters[3], Casters[4] };
                await AsValidator(Signers[0], async () =>
                {
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(stall + 1, 1, 0), out var openRung, out var undecided));
                    Assert.False(undecided);
                    Assert.True(openRung > 1);
                    for (var effective = stall - flooded; effective < stall - 1; effective++)
                        foreach (var f in fillers) await Probe(SignedBy(RungOf(effective, 0), f));
                    Assert.Empty(ElectionTexts());
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));
                });
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(culprit, stall, 1).Evidence)), Tip + 1);
                Assert.True(ok, why);
            }
            finally { Globals.Nodes.TryRemove(peer, out _); restore(); }
        }

        /// <summary>
        /// A node that stayed up took the stall block on time and, its peers five blocks ahead, the next two hours later for
        /// its own reasons. It reads that wait as a stall: a node-local over-count, bounded. The epoch's room is at most the rung
        /// cap for each elector, a rung past what the wait opens is still refused, and a lone text is never adopted.
        /// </summary>
        [Fact]
        public async Task ANodeThatTookTheNextBlockLate_OverCountsWithinItsBounds()
        {
            var peer = "10.9.9.5";
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16), ending: StoodSeconds);
                var stall = Tip;
                Globals.Nodes[peer] = new NodeInfo { NodeIP = peer, NodeHeight = stall + 5 };
                for (var i = 0; i < 3; i++) Assert.True(await Take(Next()));
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                var elector = Signers[2];
                var electors = EpochOf(stall + 1).Electors.Count;
                var head = CasterMembershipStore.GetCurrent()?.RecordHash;
                await AsValidator(Signers[0], async () =>
                {
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(stall + 1, 100, 0), out var openRung, out var undecided));
                    Assert.False(undecided);
                    Assert.Contains("never opened", VreeElection.NeverOpenedRefusal(Passing(stall + 1, openRung + 1, 0)));
                    await Probe(SignedBy(Passing(stall + 1, 100, 0), elector));
                    await Probe(SignedBy(Passing(stall + 1, openRung + 1, 0), elector));
                    var kept = Assert.Single(ElectionTexts(elector));
                    Assert.Equal(100, kept.Rung);
                    Assert.Equal((long)electors * EvidenceWatcher.MaxElectionRungsPerElector, EvidenceWatcher.ElectionEpochRoomForTests(kept.Epoch));
                });
                Assert.Equal(head, CasterMembershipStore.GetCurrent()?.RecordHash);
            }
            finally { Globals.Nodes.TryRemove(peer, out _); restore(); }
        }

        /// <summary>
        /// A restarted node (no arrival times) takes, through casters' probes, lone rung-0 texts of four electors for every
        /// block the chain moved through: each reading is undecided and kept, in its elector's share and no more, and none among
        /// the decided texts. Another elector's two texts for the epoch that did open (the blocks read a two-hour stall) still
        /// pair. On a node with its own arrival times none of the fillers' texts is kept.
        /// </summary>
        [Fact]
        public async Task UndecidedLoneTexts_DoNotGrowTheStore_AndKeepNoPairOut()
        {
            const int share = EvidenceWatcher.MaxUndecidedTextsPerSigner, heights = share + 6, floor = 32;
            EvidenceWatcher.ElectionTextsFloorForTests = floor;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                await Craft(Ordinary(heights + 110).Concat(Stall).Concat(Ordinary(3)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 5;
                var firstFlooded = stall - heights;
                ElectionsFrom(firstFlooded - 1);
                var culprit = Signers[1];
                var fillers = new[] { Signers[2], Signers[3], Casters[3], Casters[4] };
                await AsValidator(Signers[0], async () =>
                {
                    async Task Flood()
                    {
                        for (var effective = firstFlooded; effective < stall - 1; effective++)
                            foreach (var filler in fillers) await Probe(SignedBy(RungOf(effective, 0), filler));
                    }
                    await Flood();
                    Assert.Empty(ElectionTexts());

                    VreeElection.ForgetArrivalsFrom(0);   // as at a start
                    await Flood();
                    Assert.All(fillers, f => Assert.Equal(share, ElectionTextsOf(f)));
                    Assert.Equal((0, share * fillers.Length), EvidenceWatcher.ElectionTextsCountedForTests());

                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Equal((1, share * fillers.Length), EvidenceWatcher.ElectionTextsCountedForTests());
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));
                });
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(culprit, stall, 1).Evidence)), Tip + 1);
                Assert.True(ok, why);
            }
            finally { EvidenceWatcher.ElectionTextsFloorForTests = null; restore(); }
        }

        /// <summary>
        /// In a two-hour stall (rungs up to 116 open), one elector's lone texts for 100 rungs come through casters' probes:
        /// the first 64 are kept and no more, so the store does not grow past that elector's cap, and another elector's texts
        /// kept before stay. A rung past the cap is not kept, but the elector's second text for a rung it holds still pairs.
        /// </summary>
        [Fact]
        public async Task AnElectorsTextsPastItsCapInAnEpoch_AreNotKept_AndAHeldFirstTextStillPairs()
        {
            const int cap = EvidenceWatcher.MaxElectionRungsPerElector;
            var restore = SchemeTwo();
            EvidenceWatcher.ElectionTextsFloorForTests = 16;
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var (filler, other) = (Signers[1], Signers[2]);
                await AsValidator(Signers[0], async () =>
                {
                    for (var rung = 0; rung < 4; rung++) await Probe(SignedBy(Passing(stall + 1, rung, 0), other));
                    for (var rung = 0; rung < 100; rung++) await Probe(SignedBy(Passing(stall + 1, rung, 0), filler));
                    Assert.Equal(cap, ElectionTextsOf(filler));
                    Assert.Equal(cap - 1, ElectionTexts(filler).Max(x => x.Rung));
                    Assert.Equal(4, ElectionTextsOf(other));
                    Assert.Equal(cap + 4, ElectionTexts().Count);

                    // Its second texts: for a rung it holds, a pair; for a rung past its cap, nothing held to pair with.
                    await Probe(SignedBy(Passing(stall + 1, 10, 1), filler));
                    await Probe(SignedBy(Passing(stall + 1, 80, 1), filler));
                    Assert.Equal(cap, ElectionTextsOf(filler));
                    await Probe(SignedBy(Passing(stall + 1, 2, 1), other));
                });
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(filler, stall, 10).Evidence)), Tip + 1);
                Assert.True(ok, why);
                PairOf(other, stall, 2);
                Assert.Equal(2, EvidenceWatcher.HeldPairs().Count);
            }
            finally { restore(); EvidenceWatcher.ElectionTextsFloorForTests = null; }
        }
        /// <summary>
        /// In a two-hour stall, an elector first signs 64 rungs from 50 up, then double-signs a low rung. At its cap the low
        /// rung's first text takes the place of its highest rung, so its second text pairs: on a node following the chain,
        /// and on one with no arrival times.
        /// </summary>
        [Fact]
        public async Task AtItsRungCap_ALowerRungTakesTheHighestsPlace_SoADoubleSignOnALowRungPairs()
        {
            const int cap = EvidenceWatcher.MaxElectionRungsPerElector;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var culprits = new[] { (By: Signers[1], Low: 2, Restarted: false), (By: Signers[2], Low: 3, Restarted: true) };
                await AsValidator(Signers[0], async () =>
                {
                    foreach (var c in culprits)
                    {
                        if (c.Restarted) VreeElection.ForgetArrivalsFrom(0);   // as at a start
                        for (var rung = 50; rung < 50 + cap; rung++) await Probe(SignedBy(Passing(stall + 1, rung, 0), c.By));
                        Assert.Equal(cap, ElectionTextsOf(c.By));
                        await Probe(SignedBy(Passing(stall + 1, c.Low, 0), c.By));
                        Assert.Equal(cap, ElectionTextsOf(c.By));
                        Assert.Contains(ElectionTexts(c.By), x => x.Rung == c.Low);
                        Assert.DoesNotContain(ElectionTexts(c.By), x => x.Rung == 50 + cap - 1);
                        await Probe(SignedBy(Passing(stall + 1, c.Low, 1), c.By));
                    }
                });
                foreach (var c in culprits)
                {
                    var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(c.By, stall, c.Low).Evidence)), Tip + 1);
                    Assert.True(ok, why);
                }
            }
            finally { restore(); }
        }

        /// <summary>
        /// The two rules together. The per-epoch rung cap is the elector's own and never changes the row count, so it applies in
        /// a full store too: at its cap a lower rung takes its highest's place. The store-wide rule applies only when a text
        /// would add a row to a full store: the elector's text for another epoch would push out one of its own, so it is not
        /// kept; an honest elector's text takes the place of the elector's most recently kept text, never the one it kept
        /// before its flood, whose second text then pairs.
        /// </summary>
        [Fact]
        public async Task TheRungCapAndAFullStore_KeepWhatAnElectorHeldBeforeItsFlood()
        {
            const int cap = EvidenceWatcher.MaxElectionRungsPerElector;
            EvidenceWatcher.MaxElectionTextsForTests = cap + 2;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var (culprit, other, honest) = (Signers[1], Signers[2], Signers[3]);
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(Passing(stall + 1, 2, 0), culprit));   // kept before its flood
                    await Probe(SignedBy(Passing(stall + 1, 0, 0), other));
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), other));
                    for (var rung = 50; rung < 50 + cap - 1; rung++) await Probe(SignedBy(Passing(stall + 1, rung, 0), culprit));
                    Assert.Equal(cap, ElectionTextsOf(culprit));
                    Assert.Equal(cap + 2, ElectionTexts().Count);   // full

                    await Probe(SignedBy(Passing(stall + 1, 5, 0), culprit));
                    Assert.Equal(cap, ElectionTextsOf(culprit));
                    Assert.Contains(ElectionTexts(culprit), x => x.Rung == 5);
                    Assert.DoesNotContain(ElectionTexts(culprit), x => x.Rung == 50 + cap - 2);

                    await Probe(SignedBy(RungOf(stall, 0), culprit));
                    Assert.Equal(cap, ElectionTextsOf(culprit));
                    Assert.DoesNotContain(ElectionTexts(culprit), x => x.EffectiveFromHeight == stall);

                    await Probe(SignedBy(Passing(stall + 1, 3, 0), honest));
                    Assert.Equal(1, ElectionTextsOf(honest));
                    Assert.Equal(cap - 1, ElectionTextsOf(culprit));
                    Assert.DoesNotContain(ElectionTexts(culprit), x => x.Rung == 5);
                    Assert.Contains(ElectionTexts(culprit), x => x.Rung == 2);
                    Assert.Equal(2, ElectionTextsOf(other));
                    await Probe(SignedBy(Passing(stall + 1, 2, 1), culprit));
                });
                PairOf(culprit, stall, 2);
            }
            finally { EvidenceWatcher.MaxElectionTextsForTests = null; restore(); }
        }

        /// <summary>
        /// On a node with no arrival times (every reading undecided), an elector fills its share: a text at the oldest epoch, then
        /// one for each later block. Honest electors' texts take none of its places, though it holds the most, and its first text's
        /// conflict pairs. Its text for a still later block then takes the place of its oldest epoch's.
        /// </summary>
        [Fact]
        public async Task AnElectorsShareOfUndecidedTexts_IsItsOwn_AndItsOldestEpochGivesWay()
        {
            const int share = EvidenceWatcher.MaxUndecidedTextsPerSigner;
            EvidenceWatcher.ElectionTextsFloorForTests = 16;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(share + 30));
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                var first = start + 12;
                var culprit = Signers[1];
                var honest = new[] { Signers[2], Signers[3] };
                await AsValidator(Signers[0], async () =>
                {
                    VreeElection.ForgetArrivalsFrom(0);   // as at a start
                    await Probe(SignedBy(Passing(first, 1, 0), culprit));
                    for (var effective = first + 1; effective < first + share; effective++) await Probe(SignedBy(RungOf(effective, 0), culprit));
                    Assert.Equal(share, ElectionTextsOf(culprit));

                    foreach (var h in honest)
                        for (var i = 0; i < 3; i++) await Probe(SignedBy(RungOf(first + 40 + i, 0), h));
                    Assert.Equal(6, honest.Sum(ElectionTextsOf));
                    Assert.Equal(Enumerable.Range(0, share).Select(i => first + i), ElectionTexts(culprit).Select(x => x.EffectiveFromHeight).OrderBy(x => x));
                    await Probe(SignedBy(Passing(first, 1, 1), culprit));
                    PairOf(culprit, first - 1, 1);

                    await Probe(SignedBy(RungOf(first + share, 0), culprit));
                    Assert.Equal(Enumerable.Range(1, share).Select(i => first + i), ElectionTexts(culprit).Select(x => x.EffectiveFromHeight).OrderBy(x => x));
                    Assert.Equal(6, honest.Sum(ElectionTextsOf));
                });
            }
            finally { EvidenceWatcher.ElectionTextsFloorForTests = null; restore(); }
        }

        /// <summary>
        /// On a node with no arrival times, four electors' lone texts for an epoch the blocks read no stall at are kept holding
        /// no room. The same text then comes in a record that ratified: the epoch holds its room from then on, so another
        /// elector's lone texts fill past the store's least size and none of the ratified texts gives way.
        /// </summary>
        [Fact]
        public async Task AHeldUndecidedTextThatRatifies_RaisesItsEpochsRoom()
        {
            const int floor = 8, more = 12;
            EvidenceWatcher.ElectionTextsFloorForTests = floor;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(40));
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                var effective = start + 15;
                var signers = new[] { Signers[1], Signers[2], Signers[3], Casters[3] };
                var filler = Casters[4];
                await AsValidator(Signers[0], async () =>
                {
                    VreeElection.ForgetArrivalsFrom(0);   // as at a start
                    foreach (var v in signers) await Probe(SignedBy(Passing(effective, 1, 0), v));
                    Assert.Equal(signers.Length, ElectionTexts().Count);
                    Assert.All(ElectionTexts(), x => Assert.Equal(0, x.EpochCap));

                    await Probe(RatifiedBy(effective, 1, signers));
                    Assert.All(ElectionTexts(), x => Assert.True(x.Ratified));
                    Assert.Contains(ElectionTexts(), x => x.EpochCap > 0);

                    for (var e = effective + 2; e < effective + 2 + more; e++) await Probe(SignedBy(RungOf(e, 0), filler));
                    Assert.Equal(more, ElectionTextsOf(filler));
                    Assert.All(signers, v => Assert.Equal(1, ElectionTextsOf(v)));
                });
            }
            finally { EvidenceWatcher.ElectionTextsFloorForTests = null; restore(); }
        }

        /// <summary>
        /// This node's own reading counts only when it took the stall block E - 1 within a producer's allowance of E - 1's own
        /// time. The blocks read no stall here; each case notes when this node took E - 1 and E:
        /// taken 61 s late, a second before E (caught up): undecided, the lone text kept;
        /// taken 60 s late, a second before E (on time): refused as before;
        /// E - 1 stamped 60 s late, and the node held it two hours: the stall it saw opens the epoch, the text kept;
        /// E - 1 stamped an hour early, a second before E: undecided, the text kept. No stamp of E - 1 makes it refuse.
        /// </summary>
        [Fact]
        public async Task TheStallBlockTakenLate_ReadsUndecided_AndOnTimeReadsAsBefore()
        {
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16), ending: 2 * StoodSeconds);
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                var stall = Tip - 4;
                var stamp = BlockchainData.GetBlockByHeight(stall)!.Timestamp;
                var cases = new[]
                {
                    (By: Signers[1], Took: stamp + 61, Held: 1L, Kept: true),
                    (By: Signers[2], Took: stamp + 60, Held: 1L, Kept: false),
                    (By: Signers[3], Took: stamp - 60, Held: StoodSeconds, Kept: true),
                    (By: Casters[3], Took: stamp + 3_600, Held: 1L, Kept: true),
                };
                await AsValidator(Signers[0], async () =>
                {
                    foreach (var c in cases)
                    {
                        VreeElection.NoteArrival(stall, c.Took);
                        VreeElection.NoteArrival(stall + 1, c.Took + c.Held);
                        var text = SignedBy(Passing(stall + 1, 1, 0), c.By);
                        if (c.Kept) Assert.Null(VreeElection.NeverOpenedRefusal(text));
                        else Assert.Contains($"did not stall at {stall}", VreeElection.NeverOpenedRefusal(text));
                        await Probe(text);
                        Assert.Equal(c.Kept ? 1 : 0, ElectionTextsOf(c.By));
                    }
                });
            }
            finally { restore(); }
        }

        /// <summary>
        /// A decided text kept by a version before the arrival sequence has no KeptAt field. The store opens with it after a restart
        /// (no migration), reads it as null, and counts it as kept earliest: in a full store the elector's later texts give way to
        /// honest ones first, and the old text's conflict pairs.
        /// </summary>
        [Fact]
        public async Task ARowKeptBeforeTheArrivalSequence_OpensWithoutAMigration_AndCountsAsKeptEarliest()
        {
            const int total = 8;
            EvidenceWatcher.MaxElectionTextsForTests = total;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var (culprit, honest) = (Signers[1], Signers[2]);
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(Passing(stall + 1, 30, 0), culprit));
                    var raw = DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection);
                    var doc = Assert.Single(raw.FindAll().ToList());
                    foreach (var field in new[] { "KeptAt", "RecordSeq", "Rotation", "Electors" }) Assert.True(doc.Remove(field));   // as an earlier version wrote it
                    Assert.True(raw.Update(doc));
                });
                EvidenceWatcher.ForgetForTests();
                DbContext.CloseDB();
                DbContext.Initialize();
                await AsValidator(Signers[0], async () =>
                {
                    Assert.Null(Assert.Single(ElectionTexts(culprit)).KeptAt);
                    for (var rung = 1; rung < total; rung++) await Probe(SignedBy(Passing(stall + 1, rung, 0), culprit));
                    Assert.Equal(total, ElectionTextsOf(culprit));
                    for (var rung = 1; rung < 4; rung++) await Probe(SignedBy(Passing(stall + 1, rung, 0), honest));
                    Assert.Equal(3, ElectionTextsOf(honest));
                    Assert.Equal(total - 3, ElectionTextsOf(culprit));
                    Assert.Contains(ElectionTexts(culprit), x => x.Rung == 30 && x.KeptAt == null);
                    await Probe(SignedBy(Passing(stall + 1, 30, 1), culprit));
                });
                PairOf(culprit, stall, 30);
            }
            finally { EvidenceWatcher.MaxElectionTextsForTests = null; restore(); }
        }

        /// <summary>
        /// A restarted node (arrival times cleared as startup clears them). An elector sends as many lone texts for blocks the
        /// chain moved through as the store's least size, each undecided: its share is kept. It then double-signs in an election
        /// whose stall the blocks read as opened (six and a half minutes). Its decided first text is kept apart from them, taking
        /// no place of theirs; an honest elector's text and a colluder's then come between its two texts, and the second pairs.
        /// </summary>
        [Fact]
        public async Task AFillerThatThenDoubleSignsInAnOpenedElection_IsPairedOnARestartedNode()
        {
            const int floor = 256, blocks = 64, rungs = floor / blocks, share = EvidenceWatcher.MaxUndecidedTextsPerSigner;
            EvidenceWatcher.ElectionTextsFloorForTests = floor;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(80).Concat(new[] { 1L, 400L }).Concat(Ordinary(4)));
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();   // as at a start: the arrival times are forgotten
                EvidenceWatcher.ForgetForTests();
                Assert.Null(VreeElection.ArrivalAt(stall));
                var culprit = Signers[1];
                Assert.True(EpochOf(stall + 1).Electors.Count * EvidenceWatcher.ElectionTextsPerElector < floor);
                await AsValidator(Signers[0], async () =>
                {
                    for (var effective = start + 12; effective < start + 12 + blocks; effective++)
                        for (var rung = 0; rung < rungs; rung++) await Probe(SignedBy(Passing(effective, rung, 0), culprit));
                    Assert.Equal((0, share), EvidenceWatcher.ElectionTextsCountedForTests());
                    Assert.Equal(start + 12 + blocks - share / rungs, ElectionTexts(culprit).Min(x => x.EffectiveFromHeight));   // its newest epochs

                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(stall + 1, 1, 0), out _, out var undecided));
                    Assert.False(undecided);
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Contains(ElectionTexts(culprit), x => x.EffectiveFromHeight == stall + 1);
                    Assert.Equal((1, share), EvidenceWatcher.ElectionTextsCountedForTests());

                    // Traffic between its two texts: an honest elector's text in the same election, and a colluder's undecided one.
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), Signers[2]));
                    await Probe(SignedBy(RungOf(start + 13 + blocks, 0), Signers[3]));
                    Assert.Equal(1, ElectionTextsOf(Signers[2]));
                    Assert.Equal(1, ElectionTextsOf(Signers[3]));
                    Assert.Contains(ElectionTexts(culprit), x => x.EffectiveFromHeight == stall + 1);
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));
                });
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(culprit, stall, 1).Evidence)), Tip + 1);
                Assert.True(ok, why);
            }
            finally { EvidenceWatcher.ElectionTextsFloorForTests = null; restore(); }
        }

        /// <summary>
        /// At an elector's cap a lower rung takes the place of its highest rung that did not ratify, never of a ratified text:
        /// an elector holding rungs 0 to 62 and a ratified text at rung 70 sends rung 63, which is not kept; the ratified text
        /// stays and its conflict pairs. On a node following the chain, and on a restarted one.
        /// </summary>
        [Fact]
        public async Task TheCapSwap_NeverRemovesARatifiedText()
        {
            const int cap = EvidenceWatcher.MaxElectionRungsPerElector, ratifiedRung = 70;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var signers = new[] { Signers[1], Signers[2], Signers[3], Casters[3] };
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(RatifiedBy(stall + 1, ratifiedRung, signers));
                    foreach (var (elector, restarted) in new[] { (signers[0], false), (signers[1], true) })
                    {
                        if (restarted) { StartupService.SetLastBlock(); EvidenceWatcher.ForgetForTests(); }
                        for (var rung = 0; rung < cap - 1; rung++) await Probe(SignedBy(Passing(stall + 1, rung, 0), elector));
                        Assert.Equal(cap, ElectionTextsOf(elector));
                        await Probe(SignedBy(Passing(stall + 1, cap - 1, 0), elector));
                        Assert.Equal(cap, ElectionTextsOf(elector));
                        Assert.DoesNotContain(ElectionTexts(elector), x => x.Rung == cap - 1);
                        Assert.True(Assert.Single(ElectionTexts(elector), x => x.Rung == ratifiedRung).Ratified);
                        await Probe(SignedBy(Passing(stall + 1, ratifiedRung, 1), elector));
                    }
                });
                foreach (var elector in signers.Take(2))
                {
                    var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(elector, stall, ratifiedRung).Evidence)), Tip + 1);
                    Assert.True(ok, why);
                }
            }
            finally { restore(); }
        }

        /// <summary>
        /// The cost of an elector's text at its cap: the rung that gives way is found in the store's count (by signer and
        /// epoch), not by reading the signer's rows. With 4,032 more decided rows of one elector held, or every elector's share of
        /// undecided ones full, one text at its cap reads none of them whole.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnElectorsTextAtItsCap_ReadsNoneOfItsRowsWhole(bool undecided)
        {
            const int cap = EvidenceWatcher.MaxElectionRungsPerElector, otherEpochs = 62;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var elector = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    var effective = undecided ? stall - 3 : stall + 1;
                    if (undecided) StartupService.SetLastBlock();   // as at a start: a text for a block the chain moved through is undecided
                    for (var rung = 1; rung <= cap; rung++) await Probe(SignedBy(Passing(effective, rung, 0), elector));
                    var store = DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedElection>(EvidenceWatcher.ElectionCollection);
                    var held = ElectionTexts(elector).First();
                    for (var i = 0; i < otherEpochs * cap; i++)
                        store.Insert(new EvidenceWatcher.WatchedElection
                        {
                            Key = $"cost|{i}", Signer = undecided ? $"xOther{i / cap}" : elector.Address, EffectiveFromHeight = held.EffectiveFromHeight, Record = held.Record, Signature = held.Signature,
                            Payload = held.Payload, Rung = i % cap, Judged = true, Epoch = Hash(900 + i / cap), EpochCap = 0, KeptAt = i, Undecided = undecided, RecordSeq = held.RecordSeq,
                        });
                    EvidenceWatcher.ForgetForTests();
                    EvidenceWatcher.ElectionEpochRoomForTests(held.Epoch);   // the store counted again, as once a process
                    var rows = (otherEpochs + 1) * cap;
                    Assert.Equal(undecided ? (0, rows) : (rows, 0), EvidenceWatcher.ElectionTextsCountedForTests());

                    var before = EvidenceWatcher.ElectionRowsReadForTests;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    await Probe(SignedBy(Passing(effective, 0, 0), elector));
                    clock.Stop();
                    Assert.Contains(ElectionTexts(elector), x => x.Rung == 0 && x.EffectiveFromHeight == effective);
                    Assert.DoesNotContain(ElectionTexts(elector), x => x.Rung == cap);
                    Assert.Equal(0, EvidenceWatcher.ElectionRowsReadForTests - before);
                    Console.WriteLine($"[cost] one text at its cap with {rows} {(undecided ? "undecided" : "decided")} rows held: {EvidenceWatcher.ElectionRowsReadForTests - before} rows read whole, {clock.ElapsedMilliseconds} ms for the probe");
                });
            }
            finally { restore(); }
        }
        /// <summary>
        /// As the filler above, its first text in a ratified record: the ratified record's other signers' texts and a colluder's
        /// undecided one come before its second text. None of its texts gives way, and the second pairs.
        /// </summary>
        [Fact]
        public async Task AFillersRatifiedFirstText_SurvivesTrafficBeforeItsSecond()
        {
            const int floor = 128, blocks = 32, rungs = floor / blocks;
            EvidenceWatcher.ElectionTextsFloorForTests = floor;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(60).Concat(new[] { 1L, 400L }).Concat(Ordinary(4)));
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();   // as at a start
                EvidenceWatcher.ForgetForTests();
                var signers = new[] { Signers[1], Signers[2], Signers[3], Casters[3] };
                var culprit = signers[0];
                await AsValidator(Signers[0], async () =>
                {
                    for (var effective = start + 12; effective < start + 12 + blocks; effective++)
                        for (var rung = 0; rung < rungs; rung++) await Probe(SignedBy(Passing(effective, rung, 0), culprit));
                    Assert.Equal(EvidenceWatcher.MaxUndecidedTextsPerSigner, ElectionTexts().Count);

                    await Probe(RatifiedBy(stall + 1, 1, signers));
                    await Probe(SignedBy(RungOf(start + 12 + blocks, 0), Casters[4]));
                    Assert.All(signers.Skip(1), v => Assert.Equal(1, ElectionTextsOf(v)));
                    Assert.Equal(1, ElectionTextsOf(Casters[4]));
                    Assert.True(Assert.Single(ElectionTexts(culprit), x => x.EffectiveFromHeight == stall + 1).Ratified);
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));
                });
                PairOf(culprit, stall, 1);
            }
            finally { EvidenceWatcher.ElectionTextsFloorForTests = null; restore(); }
        }

        /// <summary>
        /// A short real stall (six and a half minutes: rungs up to 2 open by block times) on a restarted node. Two colluders
        /// fill one epoch of it with 64 rungs each above the open ones, and the double-signer as many in the next epoch: every
        /// such reading is undecided, though its epoch opened, and holds no room. The double-signer's decided first text is kept
        /// apart from its own undecided ones, and its second pairs.
        /// </summary>
        [Fact]
        public async Task UndecidedTextsAboveAShortStallsOpenRungs_TakeNoPlaceOfTheSignersDecidedText()
        {
            const int cap = EvidenceWatcher.MaxElectionRungsPerElector, floor = 3 * cap;
            EvidenceWatcher.ElectionTextsFloorForTests = floor;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(new[] { 1L, 400L }).Concat(Ordinary(4)));
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();   // as at a start
                EvidenceWatcher.ForgetForTests();
                var (culprit, colluders) = (Signers[1], new[] { Signers[2], Signers[3] });
                Assert.True(2L * EpochOf(stall + 1).Electors.Count * EvidenceWatcher.ElectionTextsPerElector < floor);
                await AsValidator(Signers[0], async () =>
                {
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(stall + 1, 3, 0), out var openRung, out var undecided));
                    Assert.True(undecided);
                    Assert.True(openRung >= 0);
                    foreach (var c in colluders)
                        for (var rung = 3; rung < 3 + cap; rung++) await Probe(SignedBy(Passing(stall + 1, rung, 0), c));
                    for (var rung = 3; rung < 3 + cap; rung++) await Probe(SignedBy(Passing(stall, rung, 0), culprit));
                    Assert.Equal(floor, ElectionTexts().Count);
                    Assert.All(ElectionTexts(), x => Assert.True(x.IsUndecided && x.EpochCap == 0));

                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Contains(ElectionTexts(culprit), x => x.EffectiveFromHeight == stall + 1 && !x.IsUndecided);
                    Assert.Equal((1, floor), EvidenceWatcher.ElectionTextsCountedForTests());
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));
                });
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(culprit, stall, 1).Evidence)), Tip + 1);
                Assert.True(ok, why);
            }
            finally { EvidenceWatcher.ElectionTextsFloorForTests = null; restore(); }
        }

        /// <summary>
        /// At its cap a held text below the cap never gives way: an elector holding rungs 0 to 61, an unratified 63 and a
        /// ratified 70 sends 62, which is not kept; its 63 stays and that rung's second text pairs.
        /// </summary>
        [Fact]
        public async Task AtItsCap_AHeldTextBelowTheCapNeverGivesWay()
        {
            const int cap = EvidenceWatcher.MaxElectionRungsPerElector;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var signers = new[] { Signers[1], Signers[2], Signers[3], Casters[3] };
                var elector = signers[0];
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(RatifiedBy(stall + 1, 70, signers));
                    foreach (var rung in Enumerable.Range(0, cap - 2).Append(cap - 1)) await Probe(SignedBy(Passing(stall + 1, rung, 0), elector));
                    Assert.Equal(cap, ElectionTextsOf(elector));
                    await Probe(SignedBy(Passing(stall + 1, cap - 2, 0), elector));
                    Assert.DoesNotContain(ElectionTexts(elector), x => x.Rung == cap - 2);
                    Assert.Contains(ElectionTexts(elector), x => x.Rung == cap - 1);
                    await Probe(SignedBy(Passing(stall + 1, cap - 1, 1), elector));
                });
                PairOf(elector, stall, cap - 1);
            }
            finally { restore(); }
        }

        /// <summary>
        /// Room raised as a record ratifies is written on every decided text of its epoch, so the room counted after a restart is
        /// the room held before, whichever of them remain: on a restarted node four electors ratify rung 1 of an epoch the blocks
        /// read no stall at, then rung 20, which raises the epoch's room. With the rung-20 texts removed and the node restarted
        /// the epoch still holds that room. The same when rung 20 ratifies before anything reads the store's count after a
        /// restart. Another elector's undecided text for the epoch holds no room throughout.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RoomRaisedWhenARecordRatifies_IsTheSameAfterARestart(bool restartedBefore)
        {
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(40));
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                var effective = start + 15;
                var signers = new[] { Signers[1], Signers[2], Signers[3], Casters[3] };
                var other = Casters[4];
                await AsValidator(Signers[0], async () =>
                {
                    StartupService.SetLastBlock();   // as at a start
                    await Probe(SignedBy(Passing(effective, 2, 0), other));
                    var epoch = Assert.Single(ElectionTexts(other)).Epoch;
                    Assert.Equal(-1, EvidenceWatcher.ElectionEpochRoomForTests(epoch));   // no decided text of it

                    await Probe(RatifiedBy(effective, 1, signers));
                    var before = EvidenceWatcher.ElectionEpochRoomForTests(epoch);
                    if (restartedBefore) EvidenceWatcher.ForgetForTests();   // a restart: the next text read counts the store again
                    await Probe(RatifiedBy(effective, 20, signers));
                    var room = EvidenceWatcher.ElectionEpochRoomForTests(epoch);
                    Assert.True(room > before && before > 0);
                    Assert.All(ElectionTexts().Where(x => !x.IsUndecided), x => Assert.Equal(room, x.EpochCap));
                    Assert.Equal(0, Assert.Single(ElectionTexts(), x => x.IsUndecided).EpochCap);

                    EvidenceWatcher.ForgetForTests();   // as a restart
                    Assert.Equal(room, EvidenceWatcher.ElectionEpochRoomForTests(epoch));
                    var store = DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedElection>(EvidenceWatcher.ElectionCollection);
                    Assert.Equal(signers.Length, store.DeleteMany(x => x.Rung == 20));   // as when a full store takes them
                    EvidenceWatcher.ForgetForTests();
                    Assert.Equal(room, EvidenceWatcher.ElectionEpochRoomForTests(epoch));
                });
            }
            finally { restore(); }
        }

        /// <summary>
        /// A text kept as decided by a version before the undecided flag has no such field. After a restart (the database
        /// opened again, no migration) it reads as undecided, as the code says: it is in its signer's share, takes no place among
        /// the decided texts, and is not pushed out by another signer's.
        /// </summary>
        [Fact]
        public async Task ARowWithNoUndecidedFlag_ReadsAsUndecided_AndIsInItsSignersShare()
        {
            EvidenceWatcher.MaxElectionTextsForTests = 4;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var (holder, other) = (Signers[1], Signers[2]);
                await AsValidator(Signers[0], async () =>
                {
                    foreach (var rung in new[] { 1, 2, 3 }) await Probe(SignedBy(Passing(stall + 1, rung, 0), holder));
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), other));
                    Assert.All(ElectionTexts(), x => Assert.False(x.IsUndecided));
                    var raw = DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection);
                    var doc = raw.FindAll().Single(d => d["Signer"].AsString == holder.Address && d["Rung"].AsInt32 == 1);
                    Assert.True(doc.Remove("Undecided"));   // as an earlier version wrote it
                    Assert.True(raw.Update(doc));
                });
                EvidenceWatcher.ForgetForTests();
                DbContext.CloseDB();
                DbContext.Initialize();
                await AsValidator(Signers[0], async () =>
                {
                    var old = Assert.Single(ElectionTexts(holder), x => x.Rung == 1);
                    Assert.Null(old.Undecided);
                    Assert.True(old.IsUndecided);
                    Assert.Equal((3, 1), EvidenceWatcher.ElectionTextsCountedForTests());
                    await Probe(SignedBy(Passing(stall + 1, 2, 0), other));
                    Assert.Equal(new[] { 1, 2, 3 }, ElectionTexts(holder).Select(x => x.Rung).OrderBy(r => r));
                    Assert.Equal(2, ElectionTextsOf(other));
                    Assert.Equal((4, 1), EvidenceWatcher.ElectionTextsCountedForTests());

                    // Seen again, its rung read as opened: a decided text again, for which the full store has a place only of the one holding more.
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), holder));
                    Assert.Equal((4, 1), EvidenceWatcher.ElectionTextsCountedForTests());
                    EvidenceWatcher.MaxElectionTextsForTests = 5;
                    VreeElection.ClearCachesForTests();
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), holder));
                    Assert.Equal((5, 0), EvidenceWatcher.ElectionTextsCountedForTests());
                });
            }
            finally { EvidenceWatcher.MaxElectionTextsForTests = null; restore(); }
        }

        /// <summary>
        /// Through real block adds: the stall block crafted 199 s before this node takes it (released late) reads undecided for
        /// the next block's election; one crafted 27 s before this node takes it (on time) reads as this node saw it, a moment's
        /// wait, so its lone text is refused.
        /// </summary>
        [Fact]
        public async Task TheStallBlockTakenThroughABlockAdd_LateReadsUndecided_OnTimeReadsWhatTheNodeSaw()
        {
            await StartTheChain(3);
            var start = Tip;
            await Craft(Ordinary(16), ending: 200);
            ElectionsFrom(start + 10);
            var late = Tip + 1;
            foreach (var gap in new[] { 1L, 1L, 1L, 1L }) _datedAfterParent.Enqueue(gap);
            for (var i = 0; i < 4; i++) Assert.True(await Take(Next()));
            Assert.True(VreeElection.ArrivalAt(late)!.Value - BlockchainData.GetBlockByHeight(late)!.Timestamp > BlockValidatorService.FutureBlockAllowanceSeconds);

            var onTime = Tip + 1;
            foreach (var gap in new[] { 170L, 1L, 1L, 1L }) _datedAfterParent.Enqueue(gap);
            for (var i = 0; i < 4; i++) Assert.True(await Take(Next()));
            Assert.True(VreeElection.ArrivalAt(onTime)!.Value - BlockchainData.GetBlockByHeight(onTime)!.Timestamp <= BlockValidatorService.FutureBlockAllowanceSeconds);

            var elector = Signers[2];
            await AsValidator(Signers[0], async () =>
            {
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(late + 1, 0), out _, out var undecided));
                Assert.True(undecided);
                Assert.Contains($"did not stall at {onTime}", VreeElection.NeverOpenedRefusal(RungOf(onTime + 1, 0)));
                await Probe(SignedBy(RungOf(late + 1, 0), elector));
                await Probe(SignedBy(RungOf(onTime + 1, 0), elector));
            });
            Assert.Equal(late + 1, Assert.Single(ElectionTexts(elector)).EffectiveFromHeight);
        }

        /// <summary>
        /// A record that ratifies opened its own rung, whatever this node reads: on a restarted node, at a block the chain moved
        /// through, a ratified record for rung 20 sizes its epoch's room for rungs up to 20 for every elector.
        /// </summary>
        [Fact]
        public async Task ARatifiedRecordsRoom_CoversItsOwnRung()
        {
            const int rung = 20;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(40));
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                var effective = start + 15;
                var signers = new[] { Signers[1], Signers[2], Signers[3], Casters[3] };
                await AsValidator(Signers[0], async () =>
                {
                    StartupService.SetLastBlock();   // as at a start
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(effective, rung, 0), out var openRung, out _));
                    Assert.Equal(-1, openRung);
                    await Probe(RatifiedBy(effective, rung, signers));
                    var epoch = ElectionTexts().First().Epoch;
                    Assert.Equal((long)EpochOf(effective).Electors.Count * (rung + 2), EvidenceWatcher.ElectionEpochRoomForTests(epoch));
                });
            }
            finally { restore(); }
        }
        /// <summary>
        /// The tally's picks are the picks made by reading a signer's rows whole, on the same store: a store of three signers'
        /// texts of every standing (undecided, decided, ratified; kept before KeptAt and after; several epochs and rungs,
        /// above the cap too), and after each of 200 random changes (texts kept, given way, ratified, a restart).
        /// </summary>
        [Fact]
        public async Task TheTallysPicks_AreThePicksMadeByReadingTheRows()
        {
            const int cap = EvidenceWatcher.MaxElectionRungsPerElector;
            await StartTheChain(3);
            EvidenceWatcher.ForgetForTests();
            var random = new Random(951);
            var signers = new[] { "xSignerA", "xSignerB", "xSignerC" };
            var epochs = Enumerable.Range(0, 4).Select(i => Hash(70_000 + i)).ToArray();
            var store = DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedElection>(EvidenceWatcher.ElectionCollection);
            var raw = DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection);
            EvidenceWatcher.WatchedElection Row(int n) => new()
            {
                Key = $"cmp|{n}", Signer = signers[random.Next(signers.Length)], EffectiveFromHeight = 100 + random.Next(5), Record = "{}", Signature = "x", Payload = "x",
                Rung = random.Next(cap + 20), Ratified = random.Next(4) == 0, Judged = true, Epoch = epochs[random.Next(epochs.Length)], EpochCap = random.Next(3) * 8,
                KeptAt = random.Next(5) == 0 ? null : random.Next(1_000), Undecided = random.Next(3) switch { 0 => null, 1 => true, _ => false },
                RecordSeq = random.Next(5) == 0 ? null : random.Next(4), Rotation = random.Next(4) == 0,
            };
            void Compare()
            {
                foreach (var signer in signers.Append("xNobody"))
                    foreach (var epoch in epochs)
                    {
                        var byTally = EvidenceWatcher.PicksByTallyForTests(signer, epoch);
                        Assert.Equal(EvidenceWatcher.GivingWayByReadingForTests(signer), byTally.GivingWay);
                        Assert.Equal(EvidenceWatcher.CapSwapByReadingForTests(signer, epoch), byTally.CapSwap);
                        var (seq, rotation, height, rung) = (random.Next(4), random.Next(2) == 0, 100 + random.Next(5), random.Next(cap + 20));
                        Assert.Equal(EvidenceWatcher.GivesWayToByReadingForTests(signer, epoch, seq, rotation, height, rung),
                            EvidenceWatcher.GivesWayToByTallyForTests(signer, epoch, seq, rotation, height, rung));
                    }
            }
            for (var n = 0; n < 300; n++) store.Insert(Row(n));
            foreach (var doc in raw.FindAll().Where((_, i) => i % 7 == 0).ToList()) { doc.Remove("KeptAt"); doc.Remove("Undecided"); doc.Remove("RecordSeq"); doc.Remove("Rotation"); doc.Remove("Electors"); raw.Update(doc); }
            EvidenceWatcher.ForgetForTests();
            Compare();

            // Changes the tally sees as the watcher makes them, then compared again; and a restart now and then.
            for (var step = 0; step < 200; step++)
            {
                var signer = signers[random.Next(signers.Length)];
                var epoch = epochs[random.Next(epochs.Length)];
                switch (random.Next(4))
                {
                    case 0:
                        EvidenceWatcher.KeepForTests(Row(1_000 + step));
                        break;
                    case 1:
                        EvidenceWatcher.GiveWayForTests(signer);
                        break;
                    case 2:
                        EvidenceWatcher.RatifyOneForTests(signer);
                        break;
                    default:
                        EvidenceWatcher.ForgetForTests();
                        break;
                }
                Compare();
            }
        }
        /// <summary>
        /// A ratifying record arrives first as a copy stripped of one signature, so its other signers' texts are kept as lone
        /// undecided ones, holding no room, in an epoch another elector holds 29 more of. When the real record comes, each of those
        /// texts ratifies and is a decided one, holding the epoch's room; the other elector's are not read for it.
        /// </summary>
        [Fact]
        public async Task AStrippedCopyThenTheRealRecord_ReadsNoUndecidedTextOfTheEpoch()
        {
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(40));
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                var effective = start + 15;
                var signers = new[] { Signers[1], Signers[2], Signers[3], Casters[3] };
                var filler = Casters[4];
                await AsValidator(Signers[0], async () =>
                {
                    StartupService.SetLastBlock();   // as at a start: every reading undecided
                    for (var rung = 2; rung <= 30; rung++) await Probe(SignedBy(Passing(effective, rung, 0), filler));
                    var real = RatifiedBy(effective, 1, signers);
                    var stripped = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(real))!;
                    stripped.Signatures = stripped.Signatures.Take(signers.Length - 1).ToList();
                    await Probe(stripped);
                    Assert.Equal(signers.Length - 1, signers.Count(v => ElectionTextsOf(v) == 1));
                    var epoch = ElectionTexts(filler).First().Epoch;
                    Assert.Equal(-1, EvidenceWatcher.ElectionEpochRoomForTests(epoch));

                    var before = EvidenceWatcher.ElectionRowsReadForTests;
                    await Probe(real);
                    var read = EvidenceWatcher.ElectionRowsReadForTests - before;
                    Assert.InRange(read, 0, signers.Length);
                    var room = EvidenceWatcher.ElectionEpochRoomForTests(epoch);
                    Assert.True(room > 0);
                    Assert.All(ElectionTexts().Where(x => x.Epoch == epoch), x => Assert.Equal(x.IsUndecided ? 0 : room, x.EpochCap));
                    Assert.Equal((signers.Length, 29), EvidenceWatcher.ElectionTextsCountedForTests());
                    Assert.All(signers, v => Assert.True(Assert.Single(ElectionTexts(v)).Ratified));
                });
            }
            finally { restore(); }
        }

        /// <summary>
        /// The window's prune takes its rows out of the store's count instead of dropping the count: the next text, perhaps
        /// on the block path, reads no rows whole, and what the count holds is what counting the rows again gives.
        /// </summary>
        [Fact]
        public async Task APrune_KeepsTheStoresCount_SoTheNextTextReadsNoRowsWhole()
        {
            var priorWindow = Globals.SigningRecordBlocks;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var store = DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedElection>(EvidenceWatcher.ElectionCollection);
                var (old, kept) = ("xOldSigner", "xKeptSigner");
                for (var i = 0; i < 400; i++)
                    store.Insert(new EvidenceWatcher.WatchedElection
                    {
                        Key = $"prune|{i}", Signer = i % 2 == 0 ? old : kept, EffectiveFromHeight = i % 2 == 0 ? 1 : stall + 1, Record = "{}", Signature = "x", Payload = "x",
                        Rung = i % 64, Judged = true, Epoch = Hash(80_000 + i / 64), EpochCap = 8, KeptAt = i, Undecided = i % 8 < 2,
                    });
                EvidenceWatcher.ForgetForTests();
                EvidenceWatcher.ElectionEpochRoomForTests(Hash(80_000));   // counted, as once a process
                Globals.SigningRecordBlocks = Tip - 5;   // the window now starts above the old rows
                await EvidenceWatcher.TickAsync(DateTime.UtcNow);
                Assert.Equal(200, EvidenceWatcher.ElectionTextsHeldForTests());
                Assert.DoesNotContain(ElectionTexts(), x => x.Signer == old);

                var elector = Signers[2];
                var before = EvidenceWatcher.ElectionRowsReadForTests;
                await AsValidator(Signers[0], async () => await Probe(SignedBy(Passing(stall + 1, 1, 0), elector)));
                Assert.Equal(1, ElectionTextsOf(elector));
                Assert.Equal(0, EvidenceWatcher.ElectionRowsReadForTests - before);

                var held = Enumerable.Range(0, 7).Select(e => EvidenceWatcher.ElectionEpochRoomForTests(Hash(80_000 + e))).ToList();
                var picks = EvidenceWatcher.PicksByTallyForTests(kept, Hash(80_000));
                var counted = EvidenceWatcher.ElectionTextsCountedForTests();
                Assert.Equal((151, 50), counted);
                EvidenceWatcher.ForgetForTests();
                Assert.Equal(counted, EvidenceWatcher.ElectionTextsCountedForTests());
                Assert.Equal(held, Enumerable.Range(0, 7).Select(e => EvidenceWatcher.ElectionEpochRoomForTests(Hash(80_000 + e))).ToList());
                Assert.Equal(picks, EvidenceWatcher.PicksByTallyForTests(kept, Hash(80_000)));
            }
            finally { Globals.SigningRecordBlocks = priorWindow; restore(); }
        }
    }
}
