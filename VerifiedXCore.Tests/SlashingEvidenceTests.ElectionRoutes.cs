using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The routes that take election records from peers (a caster's probe, a membership pull, an announce) refuse, before any
    /// signature is verified, a record for a rung that never opened on this chain: the chain stood less than an election's
    /// stall at the block before its effective height, or less than the rung needs. So one elector's lone texts for blocks the
    /// chain moved through keep nothing out, and a text for an epoch that did open is kept. In the store each elector has its
    /// own share, and its texts take the place of its own only.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private const long StoodSeconds = 7_200;

        /// <summary>
        /// The chain stood still at <paramref name="stall"/> for <see cref="StoodSeconds"/>: it and the block after it, crafted
        /// once just after it and certified when the stall ended, are dated that much before the blocks that follow. A stall at
        /// the tip is still going on: this node took the tip that long ago.
        /// </summary>
        private static void StoodStillAt(long stall)
        {
            var blocks = DbContext.DB.GetCollection(DbContext.RSRV_BLOCKS);
            foreach (var doc in blocks.Find(Query.LTE("Height", stall + 1)).ToList())
            {
                doc["Timestamp"] = doc["Timestamp"].AsInt64 - StoodSeconds;
                blocks.Update(doc);
            }
            if (Globals.LastBlock.Height <= stall + 1) Globals.LastBlock.Timestamp -= StoodSeconds;
            if (Globals.LastBlock.Height <= stall) Globals.LastBlockAddedTimestamp -= StoodSeconds;
        }

        /// <summary>
        /// Every block held, and the tip, dated <paramref name="seconds"/> earlier, and the blocks that follow one second after
        /// their parent: a long chain that does not run ahead of the clock.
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

        /// <summary>Rung <paramref name="rung"/> of the election this chain gives for a stall at the block before <paramref name="effective"/>, unsigned.</summary>
        private static CasterMembershipRecord RungOf(long effective, int rung, List<string>? replaced = null)
        {
            var stallHash = BlockchainData.GetBlockByHeight(effective - 1)!.Hash;
            var epoch = VreeElection.EpochOnChainUncached(Election(effective, stallHash, 0, "xC1", "xC2", "xC3"));
            Assert.NotNull(epoch);
            return epoch!.Build(MembershipChain.ChainBefore(effective)!.Last(), rung, effective, replaced);
        }

        private static VreeElection.ElectionEpoch EpochOf(long effective) =>
            VreeElection.EpochOnChainUncached(Election(effective, BlockchainData.GetBlockByHeight(effective - 1)!.Hash, 0, "xC1", "xC2", "xC3"))!;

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

        private static int ElectionTextsOf(V signer) =>
            DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedElection>(EvidenceWatcher.ElectionCollection).Count(x => x.Signer == signer.Address);

        /// <summary>
        /// Four electors post, in casters' probes, a lone rung-0 text for every block the chain moved through without a stall:
        /// 1,000 texts, more than the store holds. None is kept, and none costs a verify. An elector's two texts for one rung
        /// of the one epoch that did open (the chain stood two hours there) still make a pair, which a block takes.
        /// </summary>
        [Fact]
        public async Task LoneRungZeroTextsForBlocksTheChainMovedThroughWithoutAStall_AreRefusedOnTheProbeRoute_AndKeepNoPairOut()
        {
            const int heights = 250;
            EvidenceWatcher.MaxElectionTextsForTests = 512;
            var priorReplace = Globals.VreeRungReplaceHeight;
            Globals.VreeRungReplaceHeight = 1;
            try
            {
                await StartTheChain(3);
                DateTheChainBack(heights + 170);
                await Advance(heights + 110);
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 3;
                var firstFlooded = stall - heights;
                ElectionsFrom(firstFlooded - 1, stoodStillAt: stall);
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
                    Assert.Equal(0, EvidenceWatcher.ElectionTextsHeldForTests());
                    Assert.Equal(0, verifies);
                    SignatureService.BeforeVerifyForTests = null;

                    // The epoch that opened: rung 1 passing over either of the first two ranked, both rungs the chain gives.
                    var ranked = EpochOf(stall + 1).Ranked;
                    var a = SignedBy(RungOf(stall + 1, 1, new List<string> { ranked[0] }), culprit);
                    var b = SignedBy(RungOf(stall + 1, 1, new List<string> { ranked[1] }), culprit);
                    await Probe(a);
                    Assert.Equal(1, EvidenceWatcher.ElectionTextsHeldForTests());
                    await Probe(b);
                });
                var pair = Assert.Single(EvidenceWatcher.HeldPairs());
                Assert.Equal(SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.ElectionKind, BlockchainData.GetBlockByHeight(stall)!.Hash, 1), pair.Key);
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(pair.Evidence)), Tip + 1);
                Assert.True(ok, why);
            }
            finally
            {
                SignatureService.BeforeVerifyForTests = null;
                EvidenceWatcher.MaxElectionTextsForTests = null;
                Globals.VreeRungReplaceHeight = priorReplace;
            }
        }

        /// <summary>
        /// A lone text for the epoch that opened is kept, through the probe route, for every rung the stall opened (two hours
        /// open rung 115, and the one above it is still signed); a rung above that, and lone texts for the blocks before and
        /// after, are refused. The block the stall ended at is read from its own time (the stall's start: it was crafted
        /// then) to the block after it, and the block after that reads as an ordinary gap.
        /// </summary>
        [Fact]
        public async Task ALoneTextForAnEpochThatOpened_IsKept_ForTheRungsItOpened()
        {
            await StartTheChain(3);
            await Advance(16);
            EvidenceWatcher.ForgetForTests();
            var stall = Tip - 5;
            ElectionsFrom(stall - 1, stoodStillAt: stall);
            var elector = Signers[2];
            var open = (int)((StoodSeconds - VreeElection.ElectSeconds) / VreeElection.RungSeconds);
            await AsValidator(Signers[0], async () =>
            {
                Assert.Null(VreeElection.NeverOpenedRefusal(RungOf(stall + 1, open + 1)));
                Assert.Contains($"rung {open + 2} never opened", VreeElection.NeverOpenedRefusal(RungOf(stall + 1, open + 2)));
                Assert.Contains($"did not stall at {stall + 3}", VreeElection.NeverOpenedRefusal(RungOf(stall + 4, 0)));
                Assert.Contains($"did not stall at {stall + 1}", VreeElection.NeverOpenedRefusal(RungOf(stall + 2, 0)));
                Assert.Contains($"did not stall at {stall - 1}", VreeElection.NeverOpenedRefusal(RungOf(stall, 0)));
                await Probe(SignedBy(RungOf(stall + 1, 0), elector));
                await Probe(SignedBy(RungOf(stall + 1, open + 1), elector));
                await Probe(SignedBy(RungOf(stall + 1, open + 2), elector));
                await Probe(SignedBy(RungOf(stall + 4, 0), elector));
                await Probe(SignedBy(RungOf(stall, 0), elector));
            });
            Assert.Equal(2, ElectionTextsOf(elector));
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
                await Advance(16);
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 5;
                ElectionsFrom(stall - 1, stoodStillAt: stall);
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
        /// election, one on each of ten blocks while the chain is not stalled, are judged with the block and not kept, so they
        /// push out none of its own texts. Its first text for the epoch that opened stays, and its second one pairs.
        /// </summary>
        [Fact]
        public async Task LoneTextsARelayedBlockCarriesForTheNextBlock_AreNotKept_AndPushOutNoneOfTheSignersOwn()
        {
            var priorReplace = Globals.VreeRungReplaceHeight;
            Globals.VreeRungReplaceHeight = 1;
            try
            {
                await StartTheChain(3);
                await Advance(16);
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 5;
                ElectionsFrom(stall - 1, stoodStillAt: stall);
                var culprit = Signers[1];
                var ranked = EpochOf(stall + 1).Ranked;
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(RungOf(stall + 1, 1, new List<string> { ranked[0] }), culprit));
                    Assert.Equal(1, ElectionTextsOf(culprit));
                    for (var i = 0; i < EvidenceWatcher.MaxElectionTextsPerSigner + 2; i++)
                    {
                        var block = Next();
                        block.MembershipRecord = SignedBy(RungOf(Tip + 1, 0), culprit);
                        Assert.True(await Take(block));
                    }
                    Assert.Equal(1, ElectionTextsOf(culprit));
                    await Probe(SignedBy(RungOf(stall + 1, 1, new List<string> { ranked[1] }), culprit));
                });
                var pair = Assert.Single(EvidenceWatcher.HeldPairs());
                Assert.Equal(SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.ElectionKind, BlockchainData.GetBlockByHeight(stall)!.Hash, 1), pair.Key);
            }
            finally { Globals.VreeRungReplaceHeight = priorReplace; }
        }

        /// <summary>
        /// While the chain is stalled at the tip (this node took it two hours ago), a lone text for the next block's election
        /// comes in through the probe route and is kept. Once this node has taken a new tip, a lone text for the next block's
        /// election is not.
        /// </summary>
        [Fact]
        public async Task ALoneTextForTheNextBlock_IsKept_WhileTheChainIsStalledAtTheTip()
        {
            await StartTheChain(3);
            await Advance(16);
            EvidenceWatcher.ForgetForTests();
            ElectionsFrom(Tip - 5, stoodStillAt: Tip);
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

        /// <summary>
        /// One elector filling its share at the epoch that opened, with every rung it may sign there, pushes out no other
        /// elector's text, of a higher rung either: it keeps its share of its lowest rungs, and a text of its for a later epoch
        /// takes the place of its own highest rung of the oldest. In a full store an elector holding no text there keeps none.
        /// </summary>
        [Fact]
        public async Task OneElectorFillingItsShare_PushesOutNoOtherElectorsText()
        {
            const int share = EvidenceWatcher.MaxElectionTextsPerSigner, total = 16;
            EvidenceWatcher.MaxElectionTextsForTests = total;
            try
            {
                await StartTheChain(3);
                await Advance(16);
                EvidenceWatcher.ForgetForTests();
                var stall = Tip - 5;
                ElectionsFrom(stall - 1, stoodStillAt: stall);
                var (filler, other, third) = (Signers[2], Signers[3], Casters[3]);
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(RungOf(stall + 1, 50), other));
                    for (var rung = 0; rung < 40; rung++) await Probe(SignedBy(RungOf(stall + 1, rung), filler));
                    Assert.Equal(share, ElectionTextsOf(filler));
                    Assert.Equal(1, ElectionTextsOf(other));
                    var kept = DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedElection>(EvidenceWatcher.ElectionCollection).Find(x => x.Signer == filler.Address).ToList();
                    Assert.Equal(Enumerable.Range(0, share), kept.Select(x => x.Rung).OrderBy(r => r));

                    // A second stall, two blocks later: a later epoch.
                    StoodStillAt(stall + 2);
                    await Probe(SignedBy(RungOf(stall + 3, 0), filler));
                    kept = DbContext.DB_Config.GetCollection<EvidenceWatcher.WatchedElection>(EvidenceWatcher.ElectionCollection).Find(x => x.Signer == filler.Address).ToList();
                    Assert.Equal(share, kept.Count);
                    Assert.DoesNotContain(kept, x => x.EffectiveFromHeight == stall + 1 && x.Rung == share - 1);
                    Assert.Contains(kept, x => x.EffectiveFromHeight == stall + 3 && x.Rung == 0);

                    // The other elector fills its own share; then the store is full, and a third holding none there keeps none.
                    Assert.Equal(1, ElectionTextsOf(other));
                    for (var rung = 0; rung < share - 1; rung++) await Probe(SignedBy(RungOf(stall + 1, rung), other));
                    Assert.Equal(total, EvidenceWatcher.ElectionTextsHeldForTests());
                    await Probe(SignedBy(RungOf(stall + 1, 0), third));
                    Assert.Equal(0, ElectionTextsOf(third));
                    Assert.Equal(share, ElectionTextsOf(other));
                });
            }
            finally { EvidenceWatcher.MaxElectionTextsForTests = null; }
        }
    }
}
