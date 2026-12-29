using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The election texts a node finds in its store and did not keep under the rules of now: a share an earlier version
    /// overfilled, rows without the fields it orders a share by, rows of a branch the node left. And how the store is opened and
    /// pruned: without reading the texts, which can take more than a node has memory for.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        private static ILiteCollection<BsonDocument> ElectionRows() => DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection);

        /// <summary>A row as it is stored, of a text for an epoch no test makes, without a record that reads back.</summary>
        private static BsonDocument StoredRow(string signer, int epoch, long effective, int rung, bool undecided) => new()
        {
            ["_id"] = $"{signer}|{epoch}|{rung}", ["Signer"] = signer, ["EffectiveFromHeight"] = effective, ["Rung"] = rung, ["Ratified"] = false, ["Judged"] = true,
            ["Epoch"] = Hash(83_000 + epoch), ["EpochCap"] = 0L, ["KeptAt"] = 1_000L * epoch + rung, ["Undecided"] = undecided, ["RecordSeq"] = 1_000L, ["Rotation"] = false,
            ["Electors"] = 4, ["Signature"] = "x", ["Payload"] = "x", ["Record"] = "{}",
        };

        /// <summary>
        /// After a restart the first election record a node sees ratifies with texts it holds, of signers whose shares an earlier
        /// version overfilled, and each text is one its share is brought down by. The texts are held after it, as ratified ones,
        /// and the store's count is what is on disk.
        /// </summary>
        [Fact]
        public async Task AHeldTextTheFirstCountDrops_IsKeptWhenItsRecordRatifies()
        {
            const int others = EvidenceWatcher.MaxUndecidedTextsPerSigner + 6;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(24));
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();   // as at a start
                EvidenceWatcher.ForgetForTests();
                var effective = start + 16;
                var signers = new[] { Signers[1], Signers[2], Signers[3], Casters[3] };
                await AsValidator(Signers[0], async () =>
                {
                    foreach (var v in signers)
                    {
                        await Probe(SignedBy(Passing(effective, 1, 0), v));
                        Assert.True(Assert.Single(ElectionTexts(v)).IsUndecided);
                        ElectionRows().InsertBulk(Enumerable.Range(0, others).Select(i => StoredRow(v.Address, i / 64, effective + 1, i % 64, true)));
                    }
                    EvidenceWatcher.ForgetForTests();

                    await Probe(RatifiedBy(effective, 1, signers));
                    Assert.All(signers, v => Assert.True(Assert.Single(ElectionTexts(v), x => x.EffectiveFromHeight == effective).Ratified));
                    var (decided, undecided) = EvidenceWatcher.ElectionTextsCountedForTests();
                    Assert.Equal(ElectionTexts().Count, decided + undecided);
                    Assert.Equal(signers.Length * EvidenceWatcher.MaxUndecidedTextsPerSigner, undecided);

                    foreach (var v in signers) await Probe(SignedBy(Passing(effective, 1, 1), v));
                });
                foreach (var v in signers) PairOf(v, effective - 1, 1);
            }
            finally { restore(); }
        }

        /// <summary>
        /// An undecided text an earlier version kept, without what tells how new its epoch is (and, of an older one still, without
        /// its epoch): as the store opens it is given both from its record, so 70 texts for an earlier block do not push it out,
        /// and its signer's second text pairs with it.
        /// </summary>
        [Theory]
        [InlineData("RecordSeq", "Rotation", "Electors")]
        [InlineData("RecordSeq", "Rotation", "Electors", "Undecided", "KeptAt", "EpochCap", "Epoch", "Judged", "Ratified")]
        public async Task ATextAnEarlierVersionKept_IsNoOlderThanItsEpoch(params string[] without)
        {
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(24));
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();
                EvidenceWatcher.ForgetForTests();
                var effective = start + 18;
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(Passing(effective, 1, 0), culprit));
                    var row = Assert.Single(ElectionRows().FindAll().ToList());
                    Assert.All(without, field => Assert.True(row.Remove(field)));
                    ElectionRows().Update(row);
                    EvidenceWatcher.ForgetForTests();   // as a restart onto this version

                    for (var rung = 0; rung < EvidenceWatcher.MaxUndecidedTextsPerSigner + 6; rung++) await Probe(SignedBy(Passing(effective - 5, rung, 0), culprit));
                    Assert.Equal(EvidenceWatcher.MaxUndecidedTextsPerSigner, ElectionTextsOf(culprit));
                    var held = Assert.Single(ElectionTexts(culprit), x => x.EffectiveFromHeight == effective);
                    Assert.Equal(ConsensusMessageFormatter.NormalizeHash(EpochOf(effective).EpochHash), held.Epoch);
                    await Probe(SignedBy(Passing(effective, 1, 1), culprit));
                });
                PairOf(culprit, effective - 1, 1);
            }
            finally { restore(); }
        }

        /// <summary>
        /// An earlier version kept an elector's first text undecided, as the node had restarted during the stall, and then 70 later
        /// ones of it. The blocks show the stall by now. As the store is first counted the text leaves its signer's share for the
        /// decided ones, also when those are full, for its epoch opened and has room there; and the second text pairs with it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ATextAnEarlierVersionKept_WhoseStallTheBlocksReadNow_IsADecidedOne(bool full)
        {
            const int floor = 4;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16).Append(1L), ending: StoodSeconds);
                var effective = Tip;
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();
                EvidenceWatcher.ForgetForTests();
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    await Probe(SignedBy(Passing(effective, 1, 0), culprit));
                    var row = Assert.Single(ElectionRows().FindAll().ToList());
                    Assert.True(row["Undecided"].AsBoolean);
                    Assert.All(new[] { "RecordSeq", "Rotation", "Electors" }, field => Assert.True(row.Remove(field)));
                    ElectionRows().Update(row);
                    foreach (var gap in new[] { StoodSeconds - 60, 1L, 1L, 1L, 1L }) _datedAfterParent.Enqueue(gap);
                    await Advance(5);
                    StartupService.SetLastBlock();
                    ElectionRows().InsertBulk(Enumerable.Range(0, EvidenceWatcher.MaxUndecidedTextsPerSigner + 6).Select(i => StoredRow(culprit.Address, i / 64, Tip - 1, i % 64, true)));
                    if (full)
                    {
                        EvidenceWatcher.ElectionTextsFloorForTests = floor;
                        ElectionRows().InsertBulk(Enumerable.Range(0, floor).Select(i => StoredRow($"xDecided{i}", 70, Tip - 1, 1, false)));
                    }
                    EvidenceWatcher.ForgetForTests();   // as a restart onto this version

                    Assert.Equal((full ? floor + 1 : 1, EvidenceWatcher.MaxUndecidedTextsPerSigner), EvidenceWatcher.ElectionTextsCountedForTests());
                    Assert.False(Assert.Single(ElectionTexts(culprit), x => x.EffectiveFromHeight == effective).IsUndecided);
                    await Probe(SignedBy(Passing(effective, 1, 1), culprit));
                });
                PairOf(culprit, effective - 1, 1);
            }
            finally { EvidenceWatcher.ElectionTextsFloorForTests = null; restore(); }
        }

        /// <summary>
        /// A signer's share is full of texts for the tip of a branch the node then rolls back from. On the branch it takes instead
        /// (<paramref name="taken"/> blocks: it holds another block there, or none yet) the signer double signs for an earlier block:
        /// the texts of the branch left give way, and the two make a pair. A text of the same height that is on this chain gives
        /// none.
        /// </summary>
        [Theory]
        [InlineData(2)]
        [InlineData(4)]
        public async Task TheTextsOfABranchLeft_DoNotKeepOutThoseOfThisChain(int taken)
        {
            const int share = EvidenceWatcher.MaxUndecidedTextsPerSigner;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(24));
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();
                EvidenceWatcher.ForgetForTests();
                var (top, left) = (Tip, BlockchainData.GetBlockByHeight(Tip - 1)!.Hash);
                var effective = top - 1;
                var culprit = Signers[1];
                await AsValidator(Signers[0], async () =>
                {
                    for (var rung = 0; rung < share; rung++) await Probe(SignedBy(Passing(top, rung, 0), culprit));
                    await Probe(SignedBy(Passing(effective, 1, 0), culprit));
                    Assert.All(ElectionTexts(culprit), x => Assert.Equal(top, x.EffectiveFromHeight));   // both on this chain: the newer epoch keeps its share
                    Assert.Equal(share, ElectionTextsOf(culprit));

                    Assert.True(await BlockRollbackUtility.RollbackBlocksFast(3));
                    _datedAfterParent.Enqueue(2);   // another block than the branch's
                    await Advance(taken);
                    StartupService.SetLastBlock();
                    Assert.NotEqual(left, BlockchainData.GetBlockByHeight(top - 1)?.Hash);
                    Assert.Null(VreeElection.NeverOpenedRefusal(Passing(effective, 1, 0), out _, out var undecided));
                    Assert.True(undecided);

                    await Probe(SignedBy(Passing(effective, 1, 0), culprit));
                    Assert.Equal(share, ElectionTextsOf(culprit));
                    Assert.Single(ElectionTexts(culprit), x => x.EffectiveFromHeight == effective);
                    await Probe(SignedBy(Passing(effective, 1, 1), culprit));
                });
                PairOf(culprit, effective - 1, 1);
            }
            finally { restore(); }
        }

        /// <summary>
        /// As the store opens, only the rows an earlier version left are read whole, and as rows leave the window none is: a row of
        /// this version whose record does not even read back stops neither. More rows leave the window than go in one hold of the
        /// store's lock, and all of them go.
        /// </summary>
        [Fact]
        public async Task TheStore_IsOpenedAndPrunedWithoutReadingItsTexts()
        {
            const int leaving = 2 * EvidenceWatcher.ElectionTextsPrunedAtOnce + 10;
            var priorWindow = Globals.SigningRecordBlocks;
            try
            {
                await StartTheChain(3);
                await Craft(Ordinary(24));
                EvidenceWatcher.ForgetForTests();
                BsonDocument Unreadable(BsonDocument row) { row["Record"] = 7; return row; }
                ElectionRows().InsertBulk(Enumerable.Range(0, leaving).Select(i => Unreadable(StoredRow("xLeaving", i / 64, 1, i % 64, false))));
                ElectionRows().InsertBulk(Enumerable.Range(0, 20).Select(i => Unreadable(StoredRow("xStaying", 50, Tip - 1, i, i % 2 == 0))));
                var unjudged = StoredRow("xEarlier", 60, Tip - 1, 0, true);
                Assert.True(unjudged.Remove("Judged"));
                unjudged["Record"] = "no record";
                ElectionRows().Insert(unjudged);
                EvidenceWatcher.ForgetForTests();

                Assert.Equal(leaving + 20, EvidenceWatcher.ElectionTextsHeldForTests());   // the earlier version's row makes no pair: dropped
                Assert.Equal((leaving + 10, 10), EvidenceWatcher.ElectionTextsCountedForTests());
                Globals.SigningRecordBlocks = Tip - 5;
                await EvidenceWatcher.TickAsync(DateTime.UtcNow);
                Assert.Equal(20, ElectionRows().Count());
                Assert.Equal((10, 10), EvidenceWatcher.ElectionTextsCountedForTests());
            }
            finally { Globals.SigningRecordBlocks = priorWindow; }
        }
    }
}
