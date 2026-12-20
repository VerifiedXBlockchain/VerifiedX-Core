using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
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
    /// That reading is undecided, never "never opened": a lone text is kept in its elector's share of the store, holding no
    /// room of its own, and its second text pairs. A node with its own arrival times reads as before. Each elector keeps at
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
        /// A node following the chain while one connected peer reports the largest height the height poll accepts takes the
        /// blocks after a stall without noting when (it does not count itself as following). Three producers stamped those
        /// blocks at the stall's start: the reading is undecided, not "never opened", and an elector's two texts pair.
        /// </summary>
        [Fact]
        public async Task APeerReportingAHugeHeight_LeavesTheReadingUndecided_NotNeverOpened()
        {
            var peer = "10.9.9.7";
            var restore = SchemeTwo();
            try
            {
                var stall = await ThreeProducersStampTheStallShort(() =>
                    Globals.Nodes[peer] = new NodeInfo { NodeIP = peer, NodeHeight = long.MaxValue - 1_000_000 });   // P2PClient's bound
                Assert.NotNull(VreeElection.ArrivalAt(stall));
                Assert.Null(VreeElection.ArrivalAt(stall + 1));
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(stall + 1, 1, 0), out _, out var undecided));
                    Assert.True(undecided);
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Equal(1, ElectionTextsOf(culprit));
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));
                });
                PairOf(culprit, stall, 1);
            }
            finally { Globals.Nodes.TryRemove(peer, out _); restore(); }
        }

        /// <summary>
        /// A restarted node (no arrival times) takes, through casters' probes, lone rung-0 texts of four electors for every
        /// block the chain moved through: each reading is undecided and kept, but holds no room, so the store stays at its
        /// least size, each filler giving way to the others. Another elector's two texts for the epoch that did open (the
        /// blocks read a two-hour stall) still pair. On a node with its own arrival times none of the fillers' texts is kept.
        /// </summary>
        [Fact]
        public async Task UndecidedLoneTexts_DoNotGrowTheStore_AndKeepNoPairOut()
        {
            const int heights = 60, floor = 32;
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
                    Assert.Equal(floor, ElectionTexts().Count);
                    Assert.All(fillers, f => Assert.Equal(floor / fillers.Length, ElectionTextsOf(f)));

                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Equal(1, ElectionTextsOf(culprit));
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
    }
}
