using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The bounds of the undecided election texts: a share for each signer, which no other signer takes from, and a size for all
    /// of them; what a store an earlier version filled is brought to; and what they take on disk.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        /// <summary>
        /// With the undecided texts full, a further signer's text is not kept and no held one gives way to it. A signer whose own
        /// share is full still trades its oldest epoch's text for a newer one, and a decided text is kept all the same.
        /// </summary>
        [Fact]
        public async Task WhenTheUndecidedTextsAreFull_NoSignerTakesAnothersPlace()
        {
            const int share = EvidenceWatcher.MaxUndecidedTextsPerSigner;
            EvidenceWatcher.MaxUndecidedTextsForTests = share;
            var restore = SchemeTwo();
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(24).Concat(Stall).Concat(Ordinary(4)));
                var stall = Tip - 6;
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();   // as at a start
                EvidenceWatcher.ForgetForTests();
                var (filler, late) = (Signers[2], Signers[3]);
                await AsValidator(Signers[0], async () =>
                {
                    for (var rung = 0; rung < share; rung++) await Probe(SignedBy(Passing(start + 12, rung, 0), filler));
                    Assert.Equal((0, share), EvidenceWatcher.ElectionTextsCountedForTests());
                    await Probe(SignedBy(Passing(start + 13, 1, 0), late));
                    Assert.Equal((share, 0), (ElectionTextsOf(filler), ElectionTextsOf(late)));

                    await Probe(SignedBy(Passing(start + 13, 1, 0), filler));
                    Assert.Equal(share, ElectionTextsOf(filler));
                    Assert.Contains(ElectionTexts(filler), x => x.EffectiveFromHeight == start + 13);
                    Assert.DoesNotContain(ElectionTexts(filler), x => x.EffectiveFromHeight == start + 12 && x.Rung == share - 1);

                    await Probe(SignedBy(Passing(stall + 1, 1, 0), late));
                    Assert.Equal((1, share), EvidenceWatcher.ElectionTextsCountedForTests());
                });
            }
            finally { EvidenceWatcher.MaxUndecidedTextsForTests = null; restore(); }
        }

        /// <summary>The size of the undecided texts is a full share for every seat there can be.</summary>
        [Fact]
        public void TheUndecidedTexts_HoldAFullShareForEverySeat()
        {
            Assert.Equal(64, EvidenceWatcher.MaxUndecidedTextsPerSigner);
            Assert.Equal(32_768, EvidenceWatcher.MaxUndecidedTexts);
            Assert.True(EvidenceWatcher.MaxUndecidedTexts >= (long)ValidatorSeats.MaxSeats * EvidenceWatcher.MaxUndecidedTextsPerSigner);
        }

        /// <summary>
        /// Of two epochs of one height the one with the rotation is the newer: an elector's 64 rungs of an emergency election there
        /// give way to its rotation text, whichever later height they are for, and never the other way. A text the chain gives the
        /// next sequence number is newer than both.
        /// </summary>
        [Fact]
        public async Task ARotationsText_IsNewerThanAnEmergencyElectionsUnderTheSameRecord()
        {
            await StartTheChain(3);
            EvidenceWatcher.ForgetForTests();
            const string signer = "xRotationSigner";
            var (emergency, rotation) = (Hash(81_000), Hash(81_001));
            for (var rung = 0; rung < EvidenceWatcher.MaxUndecidedTextsPerSigner; rung++)
                EvidenceWatcher.KeepForTests(new EvidenceWatcher.WatchedElection
                {
                    Key = $"rot|{rung}", Signer = signer, EffectiveFromHeight = 120, Record = "{}", Signature = "x", Payload = "x", Rung = rung, Judged = true,
                    Epoch = emergency, KeptAt = rung, Undecided = true, RecordSeq = 7,
                });
            Assert.Equal("rot|63", EvidenceWatcher.GivesWayToByTallyForTests(signer, rotation, 7, rotation: true, 118, 3));
            Assert.Null(EvidenceWatcher.GivesWayToByTallyForTests(signer, rotation, 7, rotation: false, 118, 3));
            Assert.Null(EvidenceWatcher.GivesWayToByTallyForTests(signer, rotation, 6, rotation: true, 130, 3));
            Assert.Equal("rot|63", EvidenceWatcher.GivesWayToByTallyForTests(signer, rotation, 8, rotation: false, 121, 3));
        }

        /// <summary>
        /// A store an earlier version filled: one signer's 4,096 undecided texts, for 64 blocks without a stall at 64 rungs, without
        /// the fields this one adds. As the store is first counted the signer's share is left, its newest epoch's 64 rungs; other signers'
        /// texts and the decided ones stay, and none goes at the next count.
        /// </summary>
        [Fact]
        public async Task AStoreAnEarlierVersionFilled_IsBroughtToEachSignersShare()
        {
            const int share = EvidenceWatcher.MaxUndecidedTextsPerSigner, epochs = 64;
            await StartTheChain(3);
            await Craft(Ordinary(epochs + 4));
            StartupService.SetLastBlock();
            EvidenceWatcher.ForgetForTests();
            var oldest = Tip - epochs;
            BsonDocument OldRow(string signer, int epoch, int rung, bool? undecided)
            {
                var row = new BsonDocument
                {
                    ["_id"] = $"{signer}|{epoch}|{rung}", ["Signer"] = signer, ["EffectiveFromHeight"] = oldest + epoch, ["Record"] = "{}", ["Signature"] = "x", ["Payload"] = "x",
                    ["Rung"] = rung, ["Ratified"] = false, ["Judged"] = true, ["Epoch"] = Hash(82_000 + epoch), ["EpochCap"] = 0L, ["KeptAt"] = 1_000L * epoch + rung,
                };
                if (undecided != null) row["Undecided"] = undecided.Value;
                return row;
            }
            var store = DbContext.DB_Config.GetCollection(EvidenceWatcher.ElectionCollection);
            store.InsertBulk(Enumerable.Range(0, epochs * 64).Select(i => OldRow("xFiller", i / 64, i % 64, i % 2 == 0 ? true : null)));
            store.InsertBulk(Enumerable.Range(0, 5).Select(i => OldRow("xOther", 3, i, true)));
            store.InsertBulk(Enumerable.Range(0, 7).Select(i => OldRow("xDecided", 4, i, false)));

            await AsValidator(Signers[0], async () =>
            {
                await Task.CompletedTask;
                Assert.Equal((7, share + 5), EvidenceWatcher.ElectionTextsCountedForTests());
                var left = ElectionTexts().Where(x => x.Signer == "xFiller").ToList();
                Assert.Equal(share, left.Count);
                Assert.All(left, x => Assert.Equal(oldest + epochs - 1, x.EffectiveFromHeight));
                EvidenceWatcher.ForgetForTests();
                Assert.Equal((7, share + 5), EvidenceWatcher.ElectionTextsCountedForTests());
                Assert.Equal(share + 12, EvidenceWatcher.ElectionTextsHeldForTests());
            });
        }

        /// <summary>
        /// A measurement: the undecided texts at their size, 32,768 rows of records as an election makes them (five casters, their
        /// IPs and keys), in a database of their own, with the indexes the watcher makes. Run when asked: set VFX_TIMING=1.
        /// </summary>
        [Fact]
        public async Task TheUndecidedTexts_AtTheirSize_OnDisk()
        {
            if (Environment.GetEnvironmentVariable("VFX_TIMING") != "1") return;
            var restore = SchemeTwo();
            var path = Path.Combine(Path.GetTempPath(), $"undecided-{Guid.NewGuid():N}.db");
            try
            {
                await StartTheChain(3);
                var start = Tip;
                await Craft(Ordinary(16));
                ElectionsFrom(start + 10);
                StartupService.SetLastBlock();
                EvidenceWatcher.ForgetForTests();
                await AsValidator(Signers[0], async () => await Probe(SignedBy(Passing(start + 12, 1, 0), Signers[1])));
                var row = Assert.Single(ElectionTexts());
                var record = JsonConvert.DeserializeObject<CasterMembershipRecord>(row.Record)!;
                record.Casters = Enumerable.Range(0, VreeElection.RungSize).Select(i => new CasterInfo { Address = "R" + Hash(90_000 + i)[31..], PeerIP = $"203.0.113.{10 + i}", PublicKey = "04" + Hash(91_000 + i) + Hash(92_000 + i) }).ToList();
                row.Record = JsonConvert.SerializeObject(record);
                using (var db = new LiteDatabase(new ConnectionString { Filename = path, Connection = ConnectionType.Direct }))
                {
                    var rows = db.GetCollection<EvidenceWatcher.WatchedElection>(EvidenceWatcher.ElectionCollection);
                    rows.EnsureIndex(x => x.EffectiveFromHeight);
                    rows.EnsureIndex(x => x.Signer);
                    rows.EnsureIndex(x => x.Epoch);
                    rows.InsertBulk(Enumerable.Range(0, EvidenceWatcher.MaxUndecidedTexts).Select(i => new EvidenceWatcher.WatchedElection
                    {
                        Key = $"R{Hash(100_000 + i / 64)[31..]}|{row.Epoch}|{i % 64}", Signer = $"R{Hash(100_000 + i / 64)[31..]}", EffectiveFromHeight = row.EffectiveFromHeight, Record = row.Record,
                        Signature = row.Signature, Payload = row.Payload, Rung = i % 64, Judged = true, Epoch = row.Epoch, KeptAt = row.KeptAt + i, Undecided = true, RecordSeq = row.RecordSeq, Electors = 512,
                    }));
                    db.Checkpoint();
                }
                Console.WriteLine($"[size] {EvidenceWatcher.MaxUndecidedTexts:N0} undecided texts of {VreeElection.RungSize} casters: record {row.Record.Length:N0} bytes, payload {row.Payload.Length:N0}, "
                    + $"signature {row.Signature.Length:N0}; {new FileInfo(path).Length / 1_048_576d:N1} MB on disk");
            }
            finally { restore(); File.Delete(path); }
        }
    }
}
