using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The run of membership records a block carries, as block validation judges it: the chain starts at the first block
    /// at or after the height whose run begins with the pinned anchor; from then on a run extends the chain's record,
    /// signed by a majority of the committee before it, inside its carry window, and is in force from the next block. From
    /// the start every block needs a certificate by the chain's committee, on every node.
    /// Through BlockValidatorService.ValidateBlock.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MembershipChainRunTests : MembershipChainTestBase
    {
        private CasterMembershipRecord _anchor = null!;

        /// <summary>This node holds the four-caster record; the chain's height is the next block and that record is pinned.</summary>
        private async Task StartAtTheHeight()
        {
            await Start();
            _anchor = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
        }

        private async Task<bool> Take(Block block) => await BlockValidatorService.ValidateBlock(Relayed(block), false);

        private async Task Refused(Block block, string why)
        {
            var since = DateTime.UtcNow;
            Assert.False(await Take(block));
            Assert.Equal(new[] { RunStep }, StepsSince(since));
            Assert.True(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash)); // under its producer's signature
            Assert.Contains(why, MembershipChain.RunRefusal(block) ?? "");
        }

        [Fact]
        public async Task TheChainStarts_AtTheFirstBlockWhoseRunBeginsWithTheAnchor_AndGovernsFromTheBlockAfter()
        {
            await StartAtTheHeight();
            var first = NextBlock(null, null);
            Assert.True(await Take(first));                              // no anchor yet: nothing starts
            Assert.False(MembershipChain.ActiveAt(Tip + 1));

            var start = NextBlock(null, new List<CasterMembershipRecord> { _anchor });
            Assert.True(await Take(start));

            Assert.False(MembershipChain.ActiveAt(start.Height));       // its own block was judged as before
            Assert.Equal(_anchor.RecordHash, MembershipChain.RecordFor(start.Height + 1)!.RecordHash);
            Assert.Equal(start.Hash, Data.BlockchainData.GetBlockByHeight(start.Height)!.Hash);
            Assert.Single(Data.BlockchainData.GetBlockByHeight(start.Height)!.MembershipRun!);
        }

        /// <summary>The chain has started, and the next block carries the fourth caster's demotion, certified by the committee before it.</summary>
        private async Task<Block> TheBlockWithADemotion(bool afterAnother = false)
        {
            await StartAtTheHeight();
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));
            if (afterAnother) Assert.True(await Take(NextBlock(Casters.Take(3), null)));
            return NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, Tip + 1) });
        }

        /// <summary>A copy of the block, under its hash, its producer's signature and its certificate, with something else in or beside its run.</summary>
        private Block WithAnother(Block block, string field)
        {
            var copy = Relayed(block);
            var record = Assert.Single(copy.MembershipRun!);
            if (field == "a caster's IP") record.Casters[0].PeerIP = "10.9.9.9";
            if (field == "an unsigned list") record.Replaced = new List<string> { "|" };
            if (field == "an unsigned epoch hash") record.EpochHash = "|";
            if (field == "a carried record") copy.MembershipRecord = _anchor;
            Assert.Equal(block.Hash, copy.GetBlockHash());
            Assert.NotNull(MembershipChain.RunRefusal(copy));
            return copy;
        }

        private static async Task IsTaken(Block block)
        {
            await BlockValidatorService.ValidateBlocks();
            Assert.Equal((block.Height, block.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.Equal(JsonConvert.SerializeObject(block.MembershipRun![0].Casters), JsonConvert.SerializeObject(Data.BlockchainData.GetBlockByHeight(block.Height)!.MembershipRun![0].Casters));
        }

        /// <summary>A block's hash covers of a record in its run the number, the hash and the signatures: the copy whose run holds takes the place of one whose run does not.</summary>
        [Theory]
        [InlineData("a caster's IP", true)]
        [InlineData("a caster's IP", false)]
        [InlineData("an unsigned list", true)]
        [InlineData("an unsigned list", false)]
        [InlineData("an unsigned epoch hash", true)]
        [InlineData("an unsigned epoch hash", false)]
        [InlineData("a carried record", true)]
        [InlineData("a carried record", false)]
        public async Task OfTwoCopiesOfABlockWithARun_TheOneWhoseRunHoldsIsStaged(string field, bool copyFirst)
        {
            var block = await TheBlockWithADemotion();
            var copy = WithAnother(block, field);

            Assert.True(BlockStaging.TryStageGossip(copyFirst ? copy : block, "10.9.0.2"));
            Assert.Equal(copyFirst, BlockStaging.TryStageGossip(copyFirst ? block : copy, "10.9.0.1"));

            await IsTaken(block);
        }

        /// <summary>
        /// Where this node cannot judge a run yet, the first copy keeps its place, whichever it is. That is no verdict: once it can, the copy whose run
        /// holds takes the place of the other.
        /// </summary>
        [Theory]
        [InlineData("behind", true)]
        [InlineData("behind", false)]
        [InlineData("state not complete", true)]
        [InlineData("state not complete", false)]
        [InlineData("no records", true)]
        [InlineData("no records", false)]
        public async Task ARunThisNodeCannotJudgeYet_RefusesNoCopy(string why, bool copyFirst)
        {
            var block = await TheBlockWithADemotion(afterAnother: true);
            var copy = WithAnother(block, "a caster's IP");
            var (tip, applied) = (Globals.LastBlock, Data.StateData.StateAppliedThrough);
            Assert.True(MembershipChain.CanJudge(block));
            try
            {
                if (why == "behind") Globals.LastBlock = Data.BlockchainData.GetBlockByHeight(tip.Height - 1)!;
                if (why == "state not complete") Data.StateData.NoteStateAppliedThrough(tip.Height - 1);
                if (why == "no records") Globals.MembershipAnchorRecordHash = new string('0', 64);
                MembershipChain.ResetForTests();
                Assert.False(MembershipChain.CanJudge(block));

                Assert.True(BlockStaging.TryStageGossip(copyFirst ? copy : block, "10.9.0.2"));
                Assert.False(BlockStaging.TryStageGossip(copyFirst ? block : copy, "10.9.0.1"));
            }
            finally
            {
                Globals.LastBlock = tip;
                Data.StateData.NoteStateAppliedThrough(applied);
                Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
                MembershipChain.ResetForTests();
            }

            Assert.Equal(copyFirst, BlockStaging.TryStageGossip(copyFirst ? block : copy, "10.9.0.3"));
            await IsTaken(block);
        }

        [Fact]
        public async Task AStoredPromotion_KeepsItsSignedFieldsInBothCopies()
        {
            await StartAtTheHeight();
            var start = NextBlock(null, new List<CasterMembershipRecord> { _anchor });
            _anchor.EpochHash = "unused";
            _anchor.Replaced = new List<string> { Casters[0].Address };
            Assert.Equal(_anchor.RecordHash, CasterMembershipStore.ComputeRecordHash(_anchor));

            Assert.True(await Take(start));
            var stored = Data.BlockchainData.GetBlockByHeight(start.Height)!;
            Assert.Equal(start.Hash, stored.GetBlockHash());
            foreach (var record in new[] { Assert.Single(stored.MembershipRun!), MembershipChain.RecordFor(start.Height + 1)! })
            {
                Assert.Equal(_anchor.RecordHash, CasterMembershipStore.ComputeRecordHash(record));
                Assert.True(string.IsNullOrEmpty(record.EpochHash));
                Assert.Empty(record.Replaced);
            }
        }

        [Theory]
        [InlineData(VreeElection.EmergencyElectionChangeType)]
        [InlineData(VreeElection.ScheduledRotationChangeType)]
        [InlineData(VreeElection.MaintenanceHoldChangeType)]
        public async Task AStoredAnchor_RetainsItsSignedElectionFields(string change)
        {
            await StartAtTheHeight();
            _anchor.ChangeType = change;
            _anchor.EpochHash = new string('a', 64);
            _anchor.SchemeVersion = VreeElection.SchemeVersionV2;
            _anchor.Replaced = new List<string> { Casters[0].Address };
            _anchor.RecordHash = CasterMembershipStore.ComputeRecordHash(_anchor);
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            var start = NextBlock(null, new List<CasterMembershipRecord> { _anchor });
            Assert.True(await Take(start));
            var stored = Data.BlockchainData.GetBlockByHeight(start.Height)!;
            foreach (var record in new[] { Assert.Single(stored.MembershipRun!), MembershipChain.RecordFor(start.Height + 1)! })
            {
                Assert.Equal(_anchor.RecordHash, CasterMembershipStore.ComputeRecordHash(record));
                Assert.Equal(_anchor.EpochHash, record.EpochHash);
                Assert.Equal(_anchor.Replaced, record.Replaced);
            }
        }

        [Fact]
        public async Task AStoredPromotion_IsCheckedBeforeUnusedFieldsAreRemoved()
        {
            await StartAtTheHeight();
            _anchor.EpochHash = "a|b";
            var start = NextBlock(null, new List<CasterMembershipRecord> { _anchor });
            Assert.False(await Take(start));
            Assert.Null(Data.BlockchainData.GetBlockByHeight(start.Height));
        }

        [Fact]
        public async Task BeforeTheChainStarts_ARunThatDoesNotBeginWithTheAnchor_IsRefused()
        {
            await StartAtTheHeight();
            var demotion = Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, Tip + 1);
            await Refused(NextBlock(null, new List<CasterMembershipRecord> { demotion }), "does not begin with the anchor");

            var other = Record(3, 50, "prev", Casters.Take(3), "Promotion", Casters[2].Address);
            await Refused(NextBlock(null, new List<CasterMembershipRecord> { other }), "does not begin with the anchor");

            var tampered = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
            tampered.Casters.RemoveAt(0);                                // its pinned hash, other fields
            await Refused(NextBlock(null, new List<CasterMembershipRecord> { tampered }), "do not hash");
        }

        /// <summary>The anchor's block also carries the records signed after it, at any age: they were in force already.</summary>
        [Fact]
        public async Task TheAnchorsBlock_CarriesTheRecordsSignedAfterIt()
        {
            await StartAtTheHeight();
            var demotion = Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, 60);
            var start = NextBlock(null, new List<CasterMembershipRecord> { _anchor, demotion });
            Assert.True(await Take(start));
            Assert.Equal(demotion.RecordHash, MembershipChain.RecordFor(Tip + 1)!.RecordHash);
        }

        [Fact]
        public async Task AfterTheStart_ARunExtendsTheChainsRecord_AndIsInForceFromTheNextBlock()
        {
            await StartAtTheHeight();
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));
            var demotion = Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, Tip + 1);
            var carrier = NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { demotion });

            Assert.True(await Take(carrier));

            Assert.Equal(_anchor.RecordHash, MembershipChain.RecordFor(carrier.Height)!.RecordHash);
            Assert.Equal(demotion.RecordHash, MembershipChain.RecordFor(carrier.Height + 1)!.RecordHash);
        }

        [Fact]
        public async Task ARunOutsideItsWindow_NotChained_UnderSigned_OrOfAnotherKind_IsRefused()
        {
            await StartAtTheHeight();
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));
            var next = Tip + 1;

            var early = Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, next + 1);
            await Refused(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { early }), "after this block");

            var late = Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, next - MembershipChain.CarryWindowBlocks - 1);
            await Refused(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { late }), "at most");
            var lastInWindow = Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, next - MembershipChain.CarryWindowBlocks);
            Assert.Null(MembershipChain.RunRefusal(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { lastInWindow })));

            var gap = Record(_anchor.RecordSeq + 2, next, _anchor.RecordHash, Casters.Take(3), "Demotion", Casters[3].Address);
            await Refused(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { Signed(gap, Casters.Take(3)) }), "does not extend");
            var otherPrev = Record(_anchor.RecordSeq + 1, next, "another", Casters.Take(3), "Demotion", Casters[3].Address);
            await Refused(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { Signed(otherPrev, Casters.Take(3)) }), "does not extend");

            var underSigned = Signed(Record(_anchor.RecordSeq + 1, next, _anchor.RecordHash, Casters.Take(3), "Demotion", Casters[3].Address), Casters.Take(2));
            await Refused(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { underSigned }), "signatures 2/3");
            var byOutsiders = Signed(Record(_anchor.RecordSeq + 1, next, _anchor.RecordHash, Casters.Take(3), "Demotion", Casters[3].Address), new[] { Casters[4], Producer, Minter });
            await Refused(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { byOutsiders }), "signatures 0/3");

            var election = Next(_anchor, Casters.Skip(1).Take(3), VreeElection.EmergencyElectionChangeType, "", next);
            await Refused(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { election }), "not carried in a run");
            var reset = Next(_anchor, Casters.Take(3), CasterMembershipStore.BootstrapResetChangeType, "", next);
            await Refused(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { reset }), "not carried in a run");

            var tooMany = Enumerable.Range(0, MembershipChain.MaxRunRecords + 1).Select(_ => early).ToList();
            await Refused(NextBlock(Casters.Take(3), tooMany), "more than");

            Assert.Equal(_anchor.RecordHash, MembershipChain.RecordFor(Tip + 1)!.RecordHash);
        }

        /// <summary>Two records in one block: the second is signed by the committee the first installs.</summary>
        [Fact]
        public async Task ARunOfTwo_IsJudgedRecordByRecord()
        {
            await StartAtTheHeight();
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));
            var demotion = Next(_anchor, Casters.Take(3), "Demotion", Casters[3].Address, Tip);
            var promotion = Next(demotion, Casters.Take(3).Append(Casters[4]), "Promotion", Casters[4].Address, Tip + 1);
            Assert.True(await Take(NextBlock(Casters.Take(3), new List<CasterMembershipRecord> { demotion, promotion })));
            Assert.Equal(promotion.RecordHash, MembershipChain.RecordFor(Tip + 1)!.RecordHash);
        }
        /// <summary>
        /// From MembershipChainStartRequiredHeight a block more than StartWindowBlocks past the chain's height must follow
        /// the anchor's block or carry the anchor itself: a chain that never carries it no longer goes on with every block
        /// exempt from the caster certificate. Inside the window, and without the height, such a block is taken as before.
        /// </summary>
        [Fact]
        public async Task FromTheRequiredHeight_ABlockPastTheStartWindow_MustFollowOrCarryTheAnchor()
        {
            await StartAtTheHeight();
            var prior = Globals.MembershipChainStartRequiredHeight;
            try
            {
                Globals.MembershipChainHeight = Tip + 1 - MembershipChain.StartWindowBlocks - 1;   // the next block is the first past the window
                Assert.Null(MembershipChain.RunRefusal(NextBlock(null, null)));                     // without the rule height: as before

                Globals.MembershipChainStartRequiredHeight = Tip + 1;
                await Refused(NextBlock(null, null), "has not started");

                Globals.MembershipChainHeight = Tip + 1 - MembershipChain.StartWindowBlocks;       // the next block is the window's last
                Assert.True(await Take(NextBlock(null, null)));

                Globals.MembershipChainHeight = Tip + 1 - MembershipChain.StartWindowBlocks - 1;
                var start = NextBlock(null, new List<CasterMembershipRecord> { _anchor });
                Assert.True(await Take(start));
                Assert.Equal(_anchor.RecordHash, MembershipChain.RecordFor(start.Height + 1)!.RecordHash);
                Assert.Null(MembershipChain.NotStartedRefusal(NextBlock(Casters.Take(4), null)));  // the blocks after follow it
            }
            finally { Globals.MembershipChainStartRequiredHeight = prior; }
        }

        /// <summary>
        /// A fresh node taking blocks by download took up to StartWindowBlocks past the chain's height without a certificate
        /// on a branch that never carried the anchor, made by any producer key. From ReportV3RemainderRulesHeight, with the
        /// anchor shipped in the release, there is no window: a block at the chain's height follows or carries the anchor,
        /// and a producer that never received the anchor carries the shipped copy. Without the shipped copy, or below the
        /// height, the window stays as before.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_WithTheAnchorShipped_ABlockAtTheChainsHeightMustCarryIt()
        {
            await Start();
            var anchor = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address); // not held by this node
            var prior = (Globals.ReportV3RemainderRulesHeight, Globals.MembershipAnchorRecordJson, Globals.MembershipChainStartRequiredHeight);
            try
            {
                Globals.MembershipChainHeight = Tip + 1;
                Globals.MembershipAnchorRecordHash = anchor.RecordHash;
                Globals.MembershipChainStartRequiredHeight = Tip + 1;
                Globals.ReportV3RemainderRulesHeight = Tip + 1;

                // Not shipped: the window stays, and this node carries nothing.
                Assert.Null(MembershipChain.NotStartedRefusal(NextBlock(null, null)));
                var crafted = NextBlock(null, null);
                MembershipChain.AttachPending(crafted);
                Assert.Null(crafted.MembershipRun);

                // Shipped: the block at the chain's height without the anchor is refused; a producer carries the shipped copy.
                Globals.MembershipAnchorRecordJson = Newtonsoft.Json.JsonConvert.SerializeObject(anchor);
                await Refused(NextBlock(null, null), "has not started");
                crafted = NextBlock(null, null);
                MembershipChain.AttachPending(crafted);
                Assert.Equal(anchor.RecordHash, Assert.Single(crafted.MembershipRun!).RecordHash);
                // The block that starts the chain is judged by the anchor's committee, downloaded or not: with no certificate, or
                // one of keys the anchor does not name, it is refused (it was the one block a download took with none).
                Assert.False(await Take(NextBlock(null, new List<CasterMembershipRecord> { anchor })));
                var strangers = Enumerable.Range(0, 4).Select(_ => NewKey()).ToList();
                Assert.False(await Take(NextBlock(strangers, new List<CasterMembershipRecord> { anchor })));
                Assert.False(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(strangers, new List<CasterMembershipRecord> { anchor })), false, blockDownloads: true));
                Assert.True(BlockValidatorService.DownloadNeedsCertificate(NextBlock(null, new List<CasterMembershipRecord> { anchor })));
                var start = NextBlock(Casters.Take(4), new List<CasterMembershipRecord> { anchor });
                Assert.True(await Take(start));
                Assert.Equal(anchor.RecordHash, MembershipChain.RecordFor(start.Height + 1)!.RecordHash);

                // A shipped copy that is not the pinned record is no anchor.
                Globals.MembershipAnchorRecordJson = Newtonsoft.Json.JsonConvert.SerializeObject(Record(3, 50, "prev", Casters.Take(3), "Promotion", Casters[2].Address));
                Assert.Null(MembershipChain.ShippedAnchor());
            }
            finally { (Globals.ReportV3RemainderRulesHeight, Globals.MembershipAnchorRecordJson, Globals.MembershipChainStartRequiredHeight) = prior; }
        }

        /// <summary>Below ReportV3RemainderRulesHeight a shipped anchor changes nothing: the block at the chain's height is taken as before.</summary>
        [Fact]
        public async Task BelowTheHeight_TheStartWindowStays()
        {
            await Start();
            var anchor = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
            var prior = (Globals.ReportV3RemainderRulesHeight, Globals.MembershipAnchorRecordJson, Globals.MembershipChainStartRequiredHeight);
            try
            {
                Globals.MembershipChainHeight = Tip + 1;
                Globals.MembershipAnchorRecordHash = anchor.RecordHash;
                Globals.MembershipChainStartRequiredHeight = Tip + 1;
                Globals.MembershipAnchorRecordJson = Newtonsoft.Json.JsonConvert.SerializeObject(anchor);
                Globals.ReportV3RemainderRulesHeight = Tip + 2;
                Assert.True(await Take(NextBlock(null, null)));
            }
            finally { (Globals.ReportV3RemainderRulesHeight, Globals.MembershipAnchorRecordJson, Globals.MembershipChainStartRequiredHeight) = prior; }
        }
    }
}
