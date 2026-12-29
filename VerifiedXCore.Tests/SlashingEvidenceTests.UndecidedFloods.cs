using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What an elector signs besides, on a node that reads its epochs as undecided (it restarted), takes no first text of its
    /// newest epoch out of the evidence watcher's store before the second one comes, and keeps none out: not its texts for
    /// older epochs, nor for other rungs of the same epoch, whichever come first, nor other electors' texts in between.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        /// <summary>
        /// On a restarted node an elector has sent 80 lone texts for two blocks the chain moved through (as many as fill this
        /// store at its least size, or the elector's share). For the next such block it signs the rungs <paramref name="before"/>,
        /// then a first text for <paramref name="rung"/>, then the rungs <paramref name="after"/>; two honest electors' texts and
        /// a colluder's come in between, and then its second text for that rung. The two make a pair a block takes.
        /// </summary>
        [Theory]
        [InlineData("the text, then eight more rungs", 0, 0, 3, 4, 8)]
        [InlineData("rungs 0 to 7, then the text at rung 9", 0, 8, 9, 0, 0)]
        [InlineData("rungs 0 to 7, then a double sign at rung 20", 0, 8, 20, 0, 0)]
        [InlineData("rungs 64 to 127, then the text at rung 63, then rungs 0 to 62", 64, 64, 63, 0, 63)]
        [InlineData("the text at rung 1, then rungs 2 to 101", 0, 0, 1, 2, 100)]
        public async Task AnElectorsOtherTexts_DoNotHideItsDoubleSign_OnARestartedNode(string flood, int beforeFrom, int before, int rung, int afterFrom, int after)
        {
            Assert.NotEmpty(flood);
            const int floor = 64, older = 40;
            EvidenceWatcher.ElectionTextsFloorForTests = floor;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(24));
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();   // as at a start: this node has no arrival times
                EvidenceWatcher.ForgetForTests();
                var effective = start + 16;
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(effective, rung, 0), out _, out var undecided));
                    Assert.True(undecided);
                    foreach (var e in new[] { effective - 2, effective - 1 })
                        for (var r = 0; r < older; r++) await Probe(SignedBy(Passing(e, r, 0), culprit));

                    for (var r = beforeFrom; r < beforeFrom + before; r++) await Probe(SignedBy(Passing(effective, r, 0), culprit));
                    await Probe(SignedBy(Passing(effective, rung, 0), culprit));
                    for (var r = afterFrom; r < afterFrom + after; r++) await Probe(SignedBy(Passing(effective, r, 0), culprit));
                    foreach (var other in new[] { Signers[2], Signers[3], Casters[3] }) await Probe(SignedBy(Passing(effective, 1, 0), other));

                    await Probe(SignedBy(Passing(effective, rung, 1), culprit));
                });
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(culprit, effective - 1, rung).Evidence)), Tip + 1);
                Assert.True(ok, why);
            }
            finally { EvidenceWatcher.ElectionTextsFloorForTests = null; restore(); }
        }

        /// <summary>
        /// A node restarted during a stall takes the block that ends it, crafted at the stall's start: it reads no stall at that
        /// tip, and an elector's first text for the stall's rung is undecided. Four blocks later the blocks read the stall. The
        /// elector then signs 70 rungs for a later block: its first text, about to give way to them, is read again, is a decided
        /// one from then on, and its second text pairs.
        /// </summary>
        [Fact]
        public async Task AFirstTextWhoseStallTheBlocksReadLater_IsNotPushedOutByALaterEpochsTexts()
        {
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Append(1L), ending: StoodSeconds);
                var (stall, effective) = (Tip - 1, Tip);
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();   // as at a start
                EvidenceWatcher.ForgetForTests();
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(effective, 1, 0), out _, out var undecided));
                    Assert.True(undecided);
                    await Probe(SignedBy(Passing(effective, 1, 0), culprit));
                    Assert.True(Assert.Single(ElectionTexts(culprit)).IsUndecided);

                    foreach (var gap in new[] { StoodSeconds - 60, 1L, 1L, 1L, 1L }) _datedAfterParent.Enqueue(gap);
                    await Advance(5);
                    StartupService.SetLastBlock();   // still no arrival times of its own
                    var later = Tip - 1;
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(later, 1, 0), out _, out undecided));
                    Assert.True(undecided);
                    for (var r = 0; r < EvidenceWatcher.MaxElectionRungsPerElector + 6; r++) await Probe(SignedBy(Passing(later, r, 0), culprit));
                    Assert.False(Assert.Single(ElectionTexts(culprit), x => x.EffectiveFromHeight == effective).IsUndecided);
                    await Probe(SignedBy(Passing(effective, 1, 1), culprit));
                });
                var (ok, why) = await Verify(Sent(Signers[0], JObject.Parse(PairOf(culprit, stall, 1).Evidence)), Tip + 1);
                Assert.True(ok, why);
            }
            finally { restore(); }
        }
    }
}
