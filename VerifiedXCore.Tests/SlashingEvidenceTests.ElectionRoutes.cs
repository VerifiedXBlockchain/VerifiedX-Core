using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The routes that take election records from peers (a caster's probe, a membership pull, an announce) refuse, before any
    /// signature is verified, a lone text for a rung that never opened on this chain: the tip stood less than an election's
    /// stall at the block before its effective height, or less than the rung needs. The watcher keeps a lone text only for
    /// a rung that opened, whatever route it came by, with no cap per elector; a full store takes room from the elector
    /// holding the most. The chains here are dated as validators craft blocks: each once, as soon as its parent is the tip
    /// (so the block that ends a stall is dated at its start), or late, when the stall ends.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private const long StoodSeconds = 7_200;

        /// <summary>
        /// Every block held, and the tip, dated <paramref name="seconds"/> earlier, and the blocks that follow dated after
        /// their parent: a chain that started that long ago and does not run ahead of the clock.
        /// </summary>
        private void DateTheChainBack(long seconds)
        {
            var blocks = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);
            foreach (var doc in blocks.FindAll().ToList())
            {
                doc["Timestamp"] = doc["Timestamp"].AsInt64 - seconds;
                blocks.Update(doc);
            }
            Globals.LastBlock.Timestamp -= seconds;
            _blocksOneSecondApart = true;
        }

        /// <summary>
        /// Blocks dated <paramref name="gaps"/> seconds after their parents, taken one by one, the last one
        /// <paramref name="ending"/> seconds ago, by a node following the chain: each noted as taken at its own time.
        /// </summary>
        private async Task Craft(IEnumerable<long> gaps, long ending = 20)
        {
            var list = gaps.ToList();
            DateTheChainBack(list.Sum() + ending);
            foreach (var g in list) _datedAfterParent.Enqueue(g);
            await Advance(list.Count);
            TookEachBlockOnTime();
        }

        /// <summary>Every block this node noted taking, noted instead as taken at its own time, as a node that was live took it.</summary>
        private static void TookEachBlockOnTime()
        {
            var arrivals = DbContext.DB_Config.GetCollection<VreeElection.BlockArrival>(VreeElection.ArrivalCollection);
            foreach (var row in arrivals.FindAll().ToList())
                if (BlockchainData.GetBlockByHeight(row.Id) is { } block) { row.At = block.Timestamp; arrivals.Update(row); }
        }

        private static IEnumerable<long> Ordinary(int blocks) => Enumerable.Repeat(1L, blocks);

        /// <summary>The tip stood <see cref="StoodSeconds"/> at the block before these two: the first was crafted right after it, the second once the first arrived.</summary>
        private static IEnumerable<long> Stall => new[] { 1L, StoodSeconds };

        /// <summary>The same stall, ended by a recovery block crafted late, at its end.</summary>
        private static IEnumerable<long> StallEndedLate => new[] { StoodSeconds, 1L };

        /// <summary>Rung <paramref name="rung"/> of the election this chain gives for a stall at the block before <paramref name="effective"/>, unsigned.</summary>
        private static CasterMembershipRecord RungOf(long effective, int rung, List<string>? replaced = null) =>
            EpochOf(effective).Build(MembershipChain.ChainBefore(effective)!.Last(), rung, effective, replaced);

        private static VreeElection.ElectionEpoch EpochOf(long effective)
        {
            var epoch = VreeElection.EpochOnChainUncached(Election(effective, BlockchainData.GetBlockByHeight(effective - 1)!.Hash, 0, "xC1", "xC2", "xC3"));
            Assert.NotNull(epoch);
            return epoch!;
        }

        /// <summary>Rung <paramref name="rung"/> (scheme 2) passing over the <paramref name="place"/>-th ranked candidate.</summary>
        private static CasterMembershipRecord Passing(long effective, int rung, int place) =>
            RungOf(effective, rung, rung == 0 ? null : new List<string> { EpochOf(effective).Ranked[place] });

        private static ValidatorController Route() => new() { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        /// <summary>A caster's probe of this node's tip carrying <paramref name="records"/>, posted to ProbeTip, one pull's spacing after the last.</summary>
        private static async Task Probe(params CasterMembershipRecord[] records)
        {
            VreeService.ResetForTests();
            var tip = Globals.LastBlock;
            await Route().ProbeTip(new VreeProbe
            {
                Height = tip.Height, Hash = tip.Hash, PrevHash = tip.PrevHash, Validator = tip.Validator, Version = tip.Version, Prober = "xProber",
                Records = records.ToList(),
            });
        }

        /// <summary>
        /// Runs <paramref name="body"/> as a validator node answering probes, with the key of <paramref name="self"/>, on a
        /// chain whose elections are active.
        /// </summary>
        private static async Task AsValidator(V self, Func<Task> body)
        {
            var (priorKey, priorVree) = (VreeService.LocalKey, Globals.VreeActivationHeight);
            VreeService.LocalKey = () => (self.Address, self.Key, self.Pub);
            Globals.VreeActivationHeight = 1;
            try { await body(); }
            finally { (VreeService.LocalKey, Globals.VreeActivationHeight) = (priorKey, priorVree); VreeService.ResetForTests(); }
        }

        /// <summary>Elections on, with scheme 2 (a rung passes over named members, so one elector's two texts for a rung can differ).</summary>
        private static Action SchemeTwo()
        {
            var prior = Globals.VreeRungReplaceHeight;
            Globals.VreeRungReplaceHeight = 1;
            return () => Globals.VreeRungReplaceHeight = prior;
        }

        private static List<EvidenceWatcher.WatchedElection> ElectionTexts(V? signer = null) =>
            DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedElection>(EvidenceWatcher.ElectionCollection).FindAll()
                .Where(x => signer == null || x.Signer == signer.Address).ToList();

        private static int ElectionTextsOf(V signer) => ElectionTexts(signer).Count;

        private EvidenceWatcher.WatchedPair PairOf(V culprit, long stall, int rung) =>
            Assert.Single(EvidenceWatcher.HeldPairs(), p => p.Key == SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.ElectionKind, BlockchainData.GetBlockByHeight(stall)!.Hash, rung));

        /// <summary>
        /// Four electors post, in casters' probes, a lone rung-0 text for every block the chain moved through without a stall:
        /// 1,000 texts, more than the store holds. None is kept, and none costs a verify. An elector's two texts for one rung
        /// of the one epoch that did open (the tip stood two hours there) still make a pair, which a block takes.
        /// </summary>
        [Fact]
        public async Task LoneRungZeroTextsForBlocksTheChainMovedThroughWithoutAStall_AreRefusedOnTheProbeRoute_AndKeepNoPairOut()
        {
            const int heights = 250;
            EvidenceWatcher.MaxElectionTextsForTests = 512;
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
                Assert.All(fillers.Append(culprit), f => Assert.Contains(f.Address, EpochOf(stall + 1).Electors.Keys));

                var verifies = 0;
                SignatureService.BeforeVerifyForTests = () => verifies++;
                await AsValidator(Signers[0], async () =>
                {
                    var sent = 0;
                    for (var effective = firstFlooded; effective < stall; effective++)
                    {
                        var rung0 = RungOf(effective, 0);
                        foreach (var filler in fillers) { await Probe(SignedBy(rung0, filler)); sent++; }
                    }
                    Assert.Equal(heights * fillers.Length, sent);
                    Assert.Empty(ElectionTexts());
                    Assert.Equal(0, verifies);
                    SignatureService.BeforeVerifyForTests = null;

                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Single(ElectionTexts());
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));
                });
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(culprit, stall, 1).Evidence)), Tip + 1);
                Assert.True(ok, why);
            }
            finally
            {
                SignatureService.BeforeVerifyForTests = null;
                EvidenceWatcher.MaxElectionTextsForTests = null;
                restore();
            }
        }

        /// <summary>
        /// A lone text for the epoch that opened is kept, through the probe route, for every rung the stall opened (two hours
        /// open rung 115, and the one above it is still signed); a rung above that is refused, and so are lone texts for blocks
        /// two away from the stall's on either side. The blocks next to the stall's read as stood too: one of the two blocks
        /// after each came after the stall.
        /// </summary>
        [Fact]
        public async Task ALoneTextForAnEpochThatOpened_IsKept_ForTheRungsItOpened()
        {
            await StartTheChain(3);
            var start = Tip;
            await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
            EvidenceWatcher.ForgetForTests();
            var stall = Tip - 6;
            ElectionsFrom(start + 10);
            var elector = Signers[2];
            var open = (int)((StoodSeconds - VreeElection.ElectSeconds) / VreeElection.RungSeconds);
            await AsValidator(Signers[0], async () =>
            {
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(stall + 1, open + 1)));
                Assert.Contains($"rung {open + 2} never opened", VreeElection.NeverOpenedRefusal(RungOf(stall + 1, open + 2)));
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(stall + 2, 0)));
                Assert.Contains($"did not stall at {stall + 2}", VreeElection.NeverOpenedRefusal(RungOf(stall + 3, 0)));
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(stall, 0)));
                Assert.Contains($"did not stall at {stall - 2}", VreeElection.NeverOpenedRefusal(RungOf(stall - 1, 0)));
                await Probe(SignedBy(RungOf(stall + 1, 0), elector));
                await Probe(SignedBy(RungOf(stall + 1, open + 1), elector));
                await Probe(SignedBy(RungOf(stall + 1, open + 2), elector));
                await Probe(SignedBy(RungOf(stall + 3, 0), elector));
                await Probe(SignedBy(RungOf(stall - 1, 0), elector));
            });
            Assert.Equal(2, ElectionTextsOf(elector));
        }

        /// <summary>
        /// A stall ended by a recovery block crafted late, at the stall's end, opened its epoch as one ended by the block
        /// crafted at its start: the stand is read from the stall block's own time, whenever the next block was crafted. The
        /// two epochs before it read as opened too (a block after each came after the stall), and none before those.
        /// </summary>
        [Fact]
        public async Task AStallEndedByALateRecoveryBlock_OpensItsEpoch()
        {
            await StartTheChain(3);
            var start = Tip;
            await Craft(Ordinary(16).Concat(StallEndedLate).Concat(Ordinary(4)));
            EvidenceWatcher.ForgetForTests();
            var stall = Tip - 6;
            ElectionsFrom(start + 10);
            var elector = Signers[2];
            await AsValidator(Signers[0], async () =>
            {
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(stall + 1, 0)));
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(stall, 0)));
                Assert.Contains($"did not stall at {stall - 3}", VreeElection.NeverOpenedRefusal(RungOf(stall - 2, 0)));
                await Probe(SignedBy(RungOf(stall + 1, 0), elector));
                await Probe(SignedBy(RungOf(stall + 3, 0), elector));
            });
            var kept = Assert.Single(ElectionTexts(elector));
            Assert.Equal(stall + 1, kept.EffectiveFromHeight);
        }

        /// <summary>
        /// The block after the stall's is stamped as early as block validity allows (at its parent's time): the stand is read
        /// up to the later of the two blocks after the stall's, so the stall still opened its epoch.
        /// </summary>
        [Fact]
        public async Task AStallWhoseNextBlockIsStampedEarly_StillOpensItsEpoch()
        {
            await StartTheChain(3);
            var start = Tip;
            await Craft(Ordinary(16).Concat(new[] { 1L, 0L, StoodSeconds }).Concat(Ordinary(3)));
            EvidenceWatcher.ForgetForTests();
            var stall = Tip - 6;
            ElectionsFrom(start + 10);
            var elector = Signers[2];
            await AsValidator(Signers[0], async () =>
            {
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(stall + 1, 0)));
                await Probe(SignedBy(RungOf(stall + 1, 0), elector));
            });
            Assert.Equal(1, ElectionTextsOf(elector));
        }

        /// <summary>
        /// The producers of the three blocks after a stall stamp them all at the stall block's time, as block validity allows,
        /// so the blocks read no stall. This node was following the chain through it: it took the stall block two hours before
        /// the next. Both of an elector's texts for the stall's rung come only afterwards, through the probe route: the first is
        /// kept, as this node saw the stall itself, and the second pairs.
        /// </summary>
        [Fact]
        public async Task AStallTheBlocksHide_IsReadFromWhenThisNodeTookThem()
        {
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16), ending: 30);
                var stall = Tip;
                VreeElection.NoteArrival(stall, TimeUtil.GetTime() - StoodSeconds);   // as this node took it, two hours before the next
                foreach (var gap in new[] { 0L, 0L, 0L, 1L, 1L }) _datedAfterParent.Enqueue(gap);
                await Advance(5);
                Assert.Equal(BlockchainData.GetBlockByHeight(stall)!.Timestamp, BlockchainData.GetBlockByHeight(stall + 3)!.Timestamp);
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(stall + 1, 1, 0)));
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Equal(1, ElectionTextsOf(culprit));
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));
                });
                PairOf(culprit, stall, 1);
            }
            finally { restore(); }
        }

        /// <summary>
        /// This node took a block two hours ago, followed a branch above it, and rolled back to it (fork recovery). The block it
        /// then takes on top of it reads no stall: the time it spent on the branch it left is no stand of the chain at that block.
        /// With no time of its own for the block it rolled back to, the reading is undecided: not refused, and no rung opened.
        /// </summary>
        [Fact]
        public async Task ABlockTakenAgainAfterARollback_ReadsNoStall()
        {
            await StartTheChain(3);
            var start = Tip;
            await Craft(Ordinary(16));
            ElectionsFrom(start + 10);
            var kept = Tip - 1;
            VreeElection.NoteArrival(kept, TimeUtil.GetTime() - StoodSeconds);   // as this node first took it, two hours ago
            Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
            Assert.Equal(kept, Tip);
            Assert.Null(VreeElection.ArrivalAt(kept));
            Assert.True(await Take(Next()));
            await AsValidator(Signers[0], async () =>
            {
                await Task.CompletedTask;
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(kept + 1, 0), out var openRung, out var undecided));
                Assert.True(undecided);
                Assert.Equal(-1, openRung);
            });
        }

        /// <summary>
        /// A synced node took a block on time two hours ago, then fell behind (its peers are five blocks past it) and catches
        /// up. Its peers' heights do not stop it noting when it takes blocks, and it took the block before on time, so the time
        /// it was behind reads as a stall: its own lag, counted node-locally (bounded by the rung cap and the store's limit).
        /// The blocks it took while catching up, each long after its own time, read undecided.
        /// </summary>
        [Fact]
        public async Task CatchingUpAfterFallingBehind_ReadsItsOwnLag_AndTheBlocksTakenLateAsUndecided()
        {
            var peer = "10.9.9.9";
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16), ending: StoodSeconds);
                ElectionsFrom(start + 10);
                var behind = Tip;
                Globals.Nodes[peer] = new NodeInfo { NodeIP = peer, NodeHeight = behind + 5 };
                for (var i = 0; i < 3; i++) Assert.True(await Take(Next()));
                Assert.NotNull(VreeElection.ArrivalAt(behind + 1));
                await AsValidator(Signers[0], async () =>
                {
                    await Task.CompletedTask;
                    Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(behind + 1, 0), out var openRung, out var undecided));
                    Assert.False(undecided);
                    Assert.True(openRung >= 0);
                    Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(behind + 2, 0), out openRung, out undecided));
                    Assert.True(undecided);
                    Assert.Equal(-1, openRung);
                });
            }
            finally { Globals.Nodes.TryRemove(peer, out _); }
        }

        /// <summary>
        /// A synced node that fell behind took the block before the tip late, long after its own time (it was catching up), and
        /// then the tip. The tip is read up to its own time, not to when this node took it: the lag of a node catching up opens
        /// no rung. The reading is undecided, so a lone text for that block's election, through the probe route, is kept in its
        /// elector's share, holding no room.
        /// </summary>
        [Fact]
        public async Task AtTheTip_ANodeCatchingUpReadsNoStall()
        {
            var peer = "10.9.9.8";
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(15), ending: 1_000);
                ElectionsFrom(start + 10);
                Globals.Nodes[peer] = new NodeInfo { NodeIP = peer, NodeHeight = Tip + 5 };
                VreeElection.NoteArrival(Tip, TimeUtil.GetTime());   // it took the block before the tip 1,000 s after that block's time
                Assert.True(await Take(Next()));
                Assert.NotNull(VreeElection.ArrivalAt(Tip));
                Globals.Nodes[peer].NodeHeight = -1;
                var elector = Signers[2];
                await AsValidator(Signers[0], async () =>
                {
                    Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(Tip, 0), out var openRung, out var undecided));
                    Assert.True(undecided);
                    Assert.Equal(-1, openRung);
                    await Probe(SignedBy(RungOf(Tip, 0), elector));
                });
                Assert.Equal(1, ElectionTextsOf(elector));
            }
            finally { Globals.Nodes.TryRemove(peer, out _); }
        }

        /// <summary>
        /// A record whose signature list is missing (JSON null) is refused on the announce route like any lone text for a block
        /// the chain moved through, and in a membership pull it is left out without the rest of the peer's answer.
        /// </summary>
        [Fact]
        public async Task ARecordWithNoSignatureList_IsRefusedOnTheRoutes_WithoutDroppingTheRest()
        {
            var priorFetch = CasterDiscoveryService.FetchMembershipResponse;
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var pulled = Signers[2];
                await AsValidator(Signers[0], async () =>
                {
                    var unsigned = RungOf(stall + 3, 0);
                    unsigned.Signatures = null!;
                    Assert.Contains($"did not stall at {stall + 2}", Assert.IsType<ConflictObjectResult>(Route().AnnounceMembershipRecord(unsigned).Result).Value as string);

                    var served = new List<CasterMembershipRecord> { unsigned, SignedBy(RungOf(stall + 1, 0), pulled) };
                    CasterDiscoveryService.FetchMembershipResponse = (_, _) => Task.FromResult<MembershipRecordResponse?>(new MembershipRecordResponse { HeadSeq = served.Max(r => r.RecordSeq), Records = served });
                    await CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { "10.0.0.7" }, reconcileWhenUnchanged: false);
                    Assert.Equal(1, ElectionTextsOf(pulled));
                });
            }
            finally { CasterDiscoveryService.FetchMembershipResponse = priorFetch; }
        }

        /// <summary>
        /// For the block at the tip, the stand is read up to when this node took it, as it noted that while following the chain.
        /// A node that restarted holds no such time (startup forgets them): a lone text for the block before the tip is then read
        /// up to the tip's own time, and a chain that moved on there in a second opens no rung, however long the node was down;
        /// with no times of its own the reading is undecided, so the text is kept in its elector's share, holding no room.
        /// Taking the tip itself, long after the block before it, does not change that: nothing says when it took the block
        /// before, so its wait may be its own lag. A node that took the block before on time and the tip 1,000 s later reads
        /// the stall. A rollback forgets the time of the block it rolls back to.
        /// </summary>
        [Fact]
        public async Task AtTheTip_ARestartedNodeReadsUndecided_EvenOnceItTookTheTipLate_AndOneThatTookTheBlockBeforeOnTimeReadsTheStall()
        {
            await StartTheChain(3);
            var start = Tip;
            await Craft(Ordinary(16), ending: 1_000);
            EvidenceWatcher.ForgetForTests();
            ElectionsFrom(start + 10);
            var (first, second) = (Signers[2], Signers[3]);
            await AsValidator(Signers[0], async () =>
            {
                VreeElection.ForgetArrivalsFrom(0);   // as at a start (StartupService.SetLastBlock)
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(Tip, 0), out var openRung, out var undecided));
                Assert.True(undecided);
                Assert.Equal(-1, openRung);
                await Probe(SignedBy(RungOf(Tip, 0), first));
                Assert.Equal(1, ElectionTextsOf(first));

                // This node took the tip now, 1,000 s after the block before it was crafted: still undecided after a restart.
                VreeElection.NoteArrival(Tip, TimeUtil.GetTime());
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(Tip, 0), out openRung, out undecided));
                Assert.True(undecided);
                Assert.Equal(-1, openRung);

                // Had it taken the block before on time, the wait reads as the stall.
                VreeElection.NoteArrival(Tip - 1, BlockchainData.GetBlockByHeight(Tip - 1)!.Timestamp);
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(Tip, 0), out openRung, out undecided));
                Assert.False(undecided);
                Assert.True(openRung >= 0);
                await Probe(SignedBy(RungOf(Tip, 0), second));
                Assert.Equal(1, ElectionTextsOf(second));

                // A rollback forgets the time of the block it moves the tip to: read as after a restart.
                var rolledBack = Tip;
                Assert.NotNull(VreeElection.ArrivalAt(rolledBack));
                Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1));
                Assert.Null(VreeElection.ArrivalAt(rolledBack));
                Assert.Null(VreeElection.ArrivalAt(Tip));
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(Tip, 0), out openRung, out undecided));
                Assert.True(undecided);
                Assert.Equal(-1, openRung);
            });
        }

        /// <summary>
        /// The membership pull and the announce route refuse a lone text for a block the chain moved through, as the probe
        /// does, and keep one for the epoch that opened.
        /// </summary>
        [Fact]
        public async Task ThePullAndTheAnnounceRoute_RefuseALoneTextForABlockWithoutAStall_AndKeepOneForTheEpochThatOpened()
        {
            var priorFetch = CasterDiscoveryService.FetchMembershipResponse;
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var (pulled, announced) = (Signers[2], Signers[3]);
                var served = new List<CasterMembershipRecord>();
                CasterDiscoveryService.FetchMembershipResponse = (_, _) => Task.FromResult<MembershipRecordResponse?>(new MembershipRecordResponse { HeadSeq = served.Max(r => r.RecordSeq), Records = served.ToList() });
                await AsValidator(Signers[0], async () =>
                {
                    served.Add(SignedBy(RungOf(stall + 3, 0), pulled));
                    await CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { "10.0.0.7" }, reconcileWhenUnchanged: false);
                    Assert.Equal(0, ElectionTextsOf(pulled));
                    served[0] = SignedBy(RungOf(stall + 1, 0), pulled);
                    await CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { "10.0.0.7" }, reconcileWhenUnchanged: false);
                    Assert.Equal(1, ElectionTextsOf(pulled));

                    // The announce route takes an election up to the carry window past its height.
                    var refused = Assert.IsType<ConflictObjectResult>(Route().AnnounceMembershipRecord(SignedBy(RungOf(stall + 3, 0), announced)).Result);
                    Assert.Contains($"did not stall at {stall + 2}", refused.Value as string);
                    Assert.Equal(0, ElectionTextsOf(announced));
                    Route().AnnounceMembershipRecord(SignedBy(RungOf(stall + 1, 0), announced));
                    Assert.Equal(1, ElectionTextsOf(announced));
                });
            }
            finally { CasterDiscoveryService.FetchMembershipResponse = priorFetch; }
        }

        /// <summary>
        /// A relayed block may carry any record (it is outside the block's hash): an elector's lone texts for the next block's
        /// election, one on each of ten blocks while the chain is not stalled, are judged with the block and not kept. Its first
        /// text for the epoch that opened stays, and its second one pairs.
        /// </summary>
        [Fact]
        public async Task LoneTextsARelayedBlockCarriesForTheNextBlock_AreNotKept_AndPushOutNoneOfTheSignersOwn()
        {
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    for (var i = 0; i < 10; i++)
                    {
                        var block = Next();
                        block.MembershipRecord = SignedBy(RungOf(Tip + 1, 0), culprit);
                        Assert.True(await Take(block));
                    }
                    Assert.Equal(1, ElectionTextsOf(culprit));
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));
                });
                PairOf(culprit, stall, 1);
            }
            finally { restore(); }
        }

        /// <summary>
        /// While the chain is stalled at the tip (this node took it two hours ago), a lone text for the next block's election
        /// comes in through the probe route and is kept. Once this node has taken a new tip, a lone text for the next block's
        /// election is not.
        /// </summary>
        [Fact]
        public async Task ALoneTextForTheNextBlock_IsKept_WhileTheChainIsStalledAtTheTip()
        {
            var priorAdded = Globals.LastBlockAddedTimestamp;
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16), ending: StoodSeconds);
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                Globals.LastBlockAddedTimestamp -= StoodSeconds;   // this node took the tip as it was crafted, and has waited since
                var (first, second) = (Signers[2], Signers[3]);
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(RungOf(Tip + 1, 0), first));
                    Assert.Equal(1, ElectionTextsOf(first));
                    Assert.True(await Take(Next()));
                    Assert.Contains($"not stalled at {Tip}", VreeElection.NeverOpenedRefusal(RungOf(Tip + 1, 0)));
                    await Probe(SignedBy(RungOf(Tip + 1, 0), second));
                    Assert.Equal(0, ElectionTextsOf(second));
                });
            }
            finally { Globals.LastBlockAddedTimestamp = priorAdded; }
        }

        /// <summary>
        /// A stall of two hours opens rungs up to 116. An elector's lone texts for its first 41 rungs are all kept, past a store
        /// whose least size is 16: the store has room for every rung the epoch opened for every elector, and no cap of its own
        /// keeps any out. Its two texts for rung 40 make a pair.
        /// </summary>
        [Fact]
        public async Task InALongStall_AnElectorsTwoTextsForAHighRung_StillPair()
        {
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
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    for (var rung = 0; rung <= 40; rung++) await Probe(SignedBy(Passing(stall + 1, rung, 0), culprit));
                    Assert.Equal(41, ElectionTextsOf(culprit));
                    await Probe(SignedBy(Passing(stall + 1, 40, 1), culprit));
                });
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(culprit, stall, 40).Evidence)), Tip + 1);
                Assert.True(ok, why);
            }
            finally { restore(); EvidenceWatcher.ElectionTextsFloorForTests = null; }
        }

        /// <summary>Rung <paramref name="rung"/> passing over the first ranked candidate, ratified: signed by <paramref name="by"/>, as many as ratify.</summary>
        private static CasterMembershipRecord RatifiedBy(long effective, int rung, params V[] by)
        {
            var r = Passing(effective, rung, 0);
            var payload = CasterMembershipStore.CanonicalPayload(r);
            r.Signatures = by.Select(v => new RecordSignature { SignerAddress = v.Address, Signature = SignatureService.CreateSignature(payload, v.Key, v.Pub) })
                .OrderBy(x => x.SignerAddress, StringComparer.Ordinal).ToList();
            Assert.Equal(EpochOf(effective).RatifyNeeded, r.Signatures.Count);
            return r;
        }

        /// <summary>
        /// Ratified records for 20 rungs of a two-hour stall come in through the probe route, each with as many signatures as
        /// ratify: 80 texts, past a store whose least size is 16 and past eight for each elector. The store is sized by the rungs
        /// the stall opened for ratified records too, so every text is kept, and one signer's other text for rung 15 pairs.
        /// </summary>
        [Fact]
        public async Task RatifiedRecordsOfALongStall_AllKeepTheirTexts_AndAHighRungPairs()
        {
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
                var signers = new[] { Signers[1], Signers[2], Signers[3], Casters[3] };
                await AsValidator(Signers[0], async () =>
                {
                    for (var rung = 1; rung <= 20; rung++) await Probe(RatifiedBy(stall + 1, rung, signers));
                    Assert.Equal(80, ElectionTexts().Count);
                    Assert.All(ElectionTexts(), x => Assert.True(x.Ratified));
                    await Probe(SignedBy(Passing(stall + 1, 15, 1), signers[0]));
                });
                PairOf(signers[0], stall, 15);
            }
            finally { restore(); EvidenceWatcher.ElectionTextsFloorForTests = null; }
        }

        /// <summary>
        /// A lone text kept while the chain stalled at the tip, then seen in a record that ratified, is marked ratified on the
        /// row kept. The chain then moved on in a second (the blocks read no stall there), and after a restart the store's
        /// cleanup keeps that row, as it keeps another elector's lone text this version kept, never ratified.
        /// </summary>
        [Fact]
        public async Task ALoneTextLaterSeenRatified_SurvivesTheCleanupAfterARestart()
        {
            var priorAdded = Globals.LastBlockAddedTimestamp;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16), ending: StoodSeconds);
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                Globals.LastBlockAddedTimestamp -= StoodSeconds;   // this node took the tip as it was crafted, and has waited since
                var (alone, never) = (Signers[2], Casters[4]);
                var others = new[] { Signers[1], Signers[3], Casters[3] };
                var effective = Tip + 1;
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(Passing(effective, 1, 0), alone));
                    await Probe(SignedBy(Passing(effective, 2, 0), never));
                    Assert.False(Assert.Single(ElectionTexts(alone)).Ratified);

                    // The same text, now in a record that ratified (as the block that ends the stall carries it).
                    var ratified = RatifiedBy(effective, 1, others.Append(alone).ToArray());
                    var (epoch, prev) = (EpochOf(effective), MembershipChain.ChainBefore(effective)!.Last());
                    Assert.Null(VreeElection.ContentRefusal(epoch, prev, ratified));
                    Assert.True(Assert.Single(ElectionTexts(alone)).Ratified);

                    for (var i = 0; i < 3; i++) Assert.True(await Take(Next()));
                    TookEachBlockOnTime();
                    Assert.Contains($"did not stall at {effective - 1}", VreeElection.NeverOpenedRefusal(Passing(effective, 2, 0)));
                    EvidenceWatcher.ForgetForTests();   // as a restart
                    Assert.Equal(5, EvidenceWatcher.ElectionTextsHeldForTests());   // the four signers of the ratified record, and the lone one
                });
                Assert.True(Assert.Single(ElectionTexts(alone)).Ratified);
                Assert.False(Assert.Single(ElectionTexts(never)).Ratified);
            }
            finally { restore(); Globals.LastBlockAddedTimestamp = priorAdded; }
        }

        /// <summary>
        /// The store at its production size. 106 electors, a stall of 50 minutes (rung 46 is still signed): the electors' lone
        /// texts for every rung fill 4,935 rows, past 4,096 and short of the 5,088 the epoch holds room for. One elector's text
        /// for rung 46 comes through the probe route, then its lone text for a later, short stall (whose own room is 848). The
        /// store's size is that of the epochs it holds, not of the text that came last, so nothing gives way; its second text
        /// for rung 46 pairs.
        /// </summary>
        [Fact]
        public async Task AStoreFullOfOneLongStallsTexts_KeepsThemWhenATextOfAShortStallComes()
        {
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(new[] { 1L, 3_000L }).Concat(Ordinary(4)).Concat(new[] { 1L, 360L }).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var (longStall, shortStall) = (Tip - 12, Tip - 6);
                ElectionsFrom(start + 10);
                var extra = Enumerable.Range(0, 100).Select(_ => NewKey()).ToList();
                var own = VrfSeed.ActiveAt;
                VrfSeed.ActiveAt = h => own(h).Concat(extra.Select((v, i) => new VerifiedXCore.Bitcoin.Models.VBTCValidator
                    { ValidatorAddress = v.Address, IPAddress = $"10.0.{1 + i / 200}.{1 + i % 200}", RegistrationBlockHeight = 1, IsActive = true })).ToList();
                VreeElection.ClearCachesForTests();
                foreach (var v in extra) Bond(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1 });
                var culprit = Signers[1];
                var fillers = new[] { Signers[2], Signers[3], Casters[3], Casters[4] }.Concat(extra).ToList();
                await AsValidator(Signers[0], async () =>
                {
                    var effective = longStall + 1;
                    var (epoch, prev) = (EpochOf(effective), MembershipChain.ChainBefore(effective)!.Last());
                    Assert.Equal(106, epoch.Electors.Count);
                    CasterMembershipRecord Rung(int rung, int place = 0) => epoch.Build(prev, rung, effective, rung == 0 ? null : new List<string> { epoch.Ranked[place] });
                    Assert.Null(VreeElection.NeverOpenedRefusal(Rung(46)));
                    Assert.NotNull(VreeElection.NeverOpenedRefusal(Rung(47)));
                    for (var rung = 0; rung <= 46; rung++)
                    {
                        var r = Rung(rung);
                        foreach (var v in fillers) VreeElection.ContentRefusal(epoch, prev, SignedBy(r, v));
                        if (rung < 46) VreeElection.ContentRefusal(epoch, prev, SignedBy(r, culprit));
                    }
                    await Probe(SignedBy(Rung(46), culprit));
                    Assert.Equal(4_935, ElectionTexts().Count);

                    await Probe(SignedBy(RungOf(shortStall + 1, 0), culprit));
                    Assert.Equal(4_936, ElectionTexts().Count);
                    await Probe(SignedBy(Rung(46, 1), culprit));
                });
                PairOf(culprit, longStall, 46);
            }
            finally { restore(); }
        }

        /// <summary>
        /// A lone text kept while the chain stalled at the tip, after which the chain moved on in a second: the blocks read no
        /// stall there (as when the producers after a stall stamp their blocks at its start). After a restart the store still
        /// holds it, as this version kept it, and the signer's second text for the rung is let through the probe route, as
        /// the store holds its first, and pairs.
        /// </summary>
        [Fact]
        public async Task AHeldFirstText_SurvivesARestart_AndLetsItsSecondThroughTheRoutes()
        {
            var priorAdded = Globals.LastBlockAddedTimestamp;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16), ending: StoodSeconds);
                EvidenceWatcher.ForgetForTests();
                ElectionsFrom(start + 10);
                Globals.LastBlockAddedTimestamp -= StoodSeconds;   // this node took the tip as it was crafted, and has waited since
                var culprit = Signers[2];
                var stall = Tip;
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Equal(1, ElectionTextsOf(culprit));
                    for (var i = 0; i < 3; i++) Assert.True(await Take(Next()));
                    TookEachBlockOnTime();
                    var second = SignedBy(Passing(stall + 1, 1, 1), culprit);
                    Assert.Contains($"did not stall at {stall}", VreeElection.NeverOpenedRefusal(second));
                    EvidenceWatcher.ForgetForTests();   // as a restart
                    Assert.Equal(1, EvidenceWatcher.ElectionTextsHeldForTests());
                    Assert.Null(VreeElection.IncomingRefusal(second));
                    await Probe(second);
                });
                PairOf(culprit, stall, 1);
            }
            finally { restore(); Globals.LastBlockAddedTimestamp = priorAdded; }
        }

        /// <summary>
        /// An elector's first text for one stall's epoch stays when it then signs ten lone texts for a later stall's epoch: they
        /// take room only of a full store. Its second text for the first rung then pairs.
        /// </summary>
        [Fact]
        public async Task AnElectorsTextsForALaterEpoch_DoNotPushOutItsOwnFirstText()
        {
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(3)).Concat(Stall).Concat(Ordinary(3)));
                EvidenceWatcher.ForgetForTests();
                var (first, later) = (Tip - 10, Tip - 5);
                ElectionsFrom(start + 10);
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(Passing(first + 1, 1, 0), culprit));
                    for (var rung = 0; rung < 10; rung++) await Probe(SignedBy(Passing(later + 1, rung, 0), culprit));
                    Assert.Equal(11, ElectionTextsOf(culprit));
                    await Probe(SignedBy(Passing(first + 1, 1, 1), culprit));
                });
                PairOf(culprit, first, 1);
            }
            finally { restore(); }
        }

        /// <summary>
        /// One elector filling the store at the epoch that opened, with 40 rungs it may sign there, pushes out no other
        /// elector's text, of a higher rung either, nor one of its own: in a full store its further texts are not kept. A third
        /// elector's text then takes the place of the filler's most recently kept, the elector holding the most.
        /// </summary>
        [Fact]
        public async Task OneElectorFillingTheStore_PushesOutNoOtherElectorsText()
        {
            const int total = 16;
            EvidenceWatcher.MaxElectionTextsForTests = total;
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var (filler, other, third) = (Signers[2], Signers[3], Casters[3]);
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(RungOf(stall + 1, 50), other));
                    for (var rung = 0; rung < 40; rung++) await Probe(SignedBy(RungOf(stall + 1, rung), filler));
                    Assert.Equal(total - 1, ElectionTextsOf(filler));
                    Assert.Equal(50, Assert.Single(ElectionTexts(other)).Rung);
                    Assert.Equal(Enumerable.Range(0, total - 1), ElectionTexts(filler).Select(x => x.Rung).OrderBy(r => r));

                    await Probe(SignedBy(RungOf(stall + 1, 0), third));
                    Assert.Equal(1, ElectionTextsOf(third));
                    Assert.Equal(Enumerable.Range(0, total - 2), ElectionTexts(filler).Select(x => x.Rung).OrderBy(r => r));
                    Assert.Equal(1, ElectionTextsOf(other));
                    Assert.Equal(total, ElectionTexts().Count);
                });
            }
            finally { EvidenceWatcher.MaxElectionTextsForTests = null; }
        }

        /// <summary>
        /// A full store in which no elector holds more than one text: a new elector's text is not kept, and nobody's is pushed out.
        /// </summary>
        [Fact]
        public async Task InAFullStoreOfSingleTexts_ANewElectorsTextIsNotKept()
        {
            EvidenceWatcher.MaxElectionTextsForTests = 2;
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var (one, two, late) = (Signers[2], Signers[3], Casters[3]);
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(RungOf(stall + 1, 5), one));
                    await Probe(SignedBy(RungOf(stall + 1, 6), two));
                    await Probe(SignedBy(RungOf(stall + 1, 0), late));
                });
                Assert.Equal((1, 1, 0), (ElectionTextsOf(one), ElectionTextsOf(two), ElectionTextsOf(late)));
            }
            finally { EvidenceWatcher.MaxElectionTextsForTests = null; }
        }

        /// <summary>
        /// A store an earlier version filled: one elector's 4,096 lone texts for a block the chain moved through without a stall.
        /// When the store opens after the upgrade they are dropped, as they would not be kept now, and another elector's two
        /// texts for the epoch that opened make a pair. A text for the tip's block is left. The rows are written as that version
        /// wrote them, without the fields this one adds.
        /// </summary>
        [Fact]
        public async Task AStoreFilledByAnEarlierVersion_IsReconciledWhenItOpens()
        {
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Concat(Stall).Concat(Ordinary(4)));
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                var (filler, culprit) = (Signers[2], Signers[1]);
                var moved = stall - 2;
                var epoch = EpochOf(moved);
                var prev = MembershipChain.ChainBefore(moved)!.Last();
                // Rows as the earlier version wrote them: none of the fields this version adds (Judged, Epoch, EpochCap, Ratified).
                LiteDB.BsonDocument OldRow(V by, long effective, int rung, CasterMembershipRecord r) => new()
                {
                    ["_id"] = SlashingEvidence.OffenceKey(by.Address, SlashingEvidence.ElectionKind, ConsensusMessageFormatter.NormalizeHash(r.EpochHash), rung),
                    ["Signer"] = by.Address, ["EffectiveFromHeight"] = effective, ["Record"] = JsonConvert.SerializeObject(r), ["Rung"] = rung,
                    ["Signature"] = SignedBy(r, by).Signatures[0].Signature, ["Payload"] = CasterMembershipStore.CanonicalPayload(r),
                };
                var store = DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection);
                store.InsertBulk(Enumerable.Range(0, EvidenceWatcher.MaxElectionTexts).Select(rung => OldRow(filler, moved, rung, epoch.Build(prev, rung, moved))));
                Assert.Equal(EvidenceWatcher.MaxElectionTexts, ElectionTextsOf(filler));
                Assert.All(store.FindAll().Take(3), d => Assert.False(d.ContainsKey("Judged") || d.ContainsKey("Epoch") || d.ContainsKey("Ratified")));
                var tipSigner = Casters[3];
                store.Insert(OldRow(tipSigner, Tip, 0, EpochOf(Tip).Build(MembershipChain.ChainBefore(Tip)!.Last(), 0, Tip)));
                EvidenceWatcher.ForgetForTests();   // as a restart onto the new version

                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(Passing(stall + 1, 1, 0), culprit));
                    Assert.Equal(0, ElectionTextsOf(filler));
                    Assert.Equal(1, ElectionTextsOf(tipSigner));
                    await Probe(SignedBy(Passing(stall + 1, 1, 1), culprit));
                });
                PairOf(culprit, stall, 1);
            }
            finally { restore(); }
        }
    }
}
