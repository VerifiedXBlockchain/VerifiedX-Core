using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The attested headers' heights and times kept in memory (AttestedHeaderTimes) answer as the rows do, whatever wrote them;
    /// <see cref="FirstSinceByRows"/> and <see cref="FirstTimedByRows"/> are those reads, kept as they were.
    /// </summary>
    [Collection("DbContextSequential")]
    public class AttestedHeaderTimesTests : IDisposable
    {
        private const uint Start = 1_760_000_000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public AttestedHeaderTimesTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"headertimes_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static ILiteCollection<AttestedHeaderRow> Rows(LiteDatabase db) => db.GetCollection<AttestedHeaderRow>(BtcAttestStore.Headers);

        internal static long FirstSinceByRows(long due, LiteDatabase db) =>
            Rows(db).Find(x => x.LastModifiedHeight >= due).Where(x => x.AttestedAtVfxHeight >= due).Select(x => x.Height).DefaultIfEmpty(long.MaxValue).Min();

        internal static long FirstTimedByRows(long unixTime, long below, long floor, LiteDatabase db)
        {
            var headers = Rows(db);
            var first = below;
            for (var h = below - 1; h >= Math.Max(floor, 0); h--)
            {
                var row = headers.FindById(h);
                if (row == null || !row.Active) break;
                try { if (NBitcoin.BlockHeader.Parse(row.Hex, NBitcoin.Network.Main).BlockTime.ToUnixTimeSeconds() < unixTime) break; }
                catch { break; }
                first = h;
            }
            return first;
        }

        private static string HexAt(uint time) =>
            Convert.ToHexString(new byte[68].Concat(BitConverter.GetBytes(time)).Concat(BitConverter.GetBytes(0x207fffffu)).Concat(new byte[4]).ToArray()).ToLowerInvariant();

        private static AttestedHeaderRow Header(long height, long attestedAt, uint? time = null) => new()
        {
            Height = height, Hash = "h" + height, Hex = HexAt(time ?? Start + (uint)height * 600), AttestedAtVfxHeight = attestedAt, LastModifiedHeight = attestedAt,
        };

        private LiteDatabase Open(string file) => DbContext.OpenAttestation(new LiteEngine(new EngineSettings { Filename = Path.Combine(_tempRoot, file) }), DbContext.DB_BtcAttest.Mapper);

        private sealed record Asked(long Due, long Time, long Below, long Floor)
        {
            public (long Since, long Timed) ByRows(LiteDatabase db) => (FirstSinceByRows(Due, db), FirstTimedByRows(Time, Below, Floor, db));
            public (long Since, long Timed) Kept(LiteDatabase db) => (AttestedHeaderTimes.FirstSince(Due, db), AttestedHeaderTimes.FirstTimedFrom(Time, Below, Floor, db));
        }

        private const int Lowest = 100, Heights = 40;

        /// <summary>A watch from the heights and times about: also of a time before every header, below nothing attested and with no floor.</summary>
        private static Asked Some(Random random) => new(random.Next(0, 70),
            random.Next(5) == 0 ? 0 : Start + random.Next(Lowest - 5, Lowest + Heights + 5) * 600, random.Next(Lowest - 5, Lowest + Heights + 5), random.Next(4) == 0 ? -1 : random.Next(Lowest - 5, Lowest + Heights));

        /// <summary>The same answers from memory and from the rows, to questions at random; how many of them found a header.</summary>
        private static int AssertAsTheRows(LiteDatabase db, Random random, int asked = 25)
        {
            var found = 0;
            for (var i = 0; i < asked; i++)
            {
                var ask = Some(random);
                var (rows, kept) = (ask.ByRows(db), ask.Kept(db));
                Assert.True(rows == kept, $"{ask}: the rows give {rows}, memory {kept}");
                if (rows.Since != long.MaxValue && rows.Timed != ask.Below) found++;
            }
            return found;
        }

        /// <summary>
        /// Headers at random: times that do not rise with the height, attested out of order and written again since, inactive, unreadable and
        /// missing, written one by one, many at once, by a condition and deleted. After every few writes, inside a transaction, once it is
        /// kept or taken back, for another thread meanwhile, after a wipe, and in a store opened again.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void TheAnswers_AreThoseOfTheRows_WhateverWroteThem(int seed)
        {
            var random = new Random(seed);
            var db = Open("headers.db");
            int found = 0, keptBack = 0;
            try
            {
                AttestedHeaderRow Some_()
                {
                    var height = random.Next(Lowest, Lowest + Heights);
                    var row = Header(height, random.Next(10, 60), Start + (uint)((height + random.Next(-6, 7)) * 600));
                    if (random.Next(3) == 0) row.LastModifiedHeight = random.Next(10, 70);
                    row.Active = random.Next(8) != 0;
                    if (random.Next(20) == 0) row.Hex = random.Next(2) == 0 ? "" : "00ff";
                    return row;
                }
                void Write()
                {
                    var rows = Rows(db);
                    switch (random.Next(12))
                    {
                        case 0: rows.Delete((long)random.Next(Lowest, Lowest + Heights)); break;
                        case 1:
                            var from = (long)random.Next(Lowest, Lowest + Heights);
                            rows.DeleteMany(h => h.Height >= from && h.Height < from + 3);
                            break;
                        case 2: rows.UpdateMany("{ Active: false }", $"_id = {random.Next(Lowest, Lowest + Heights)}"); break;
                        case 3: // as a shorter branch leaves those above its tip (BtcAttestApply)
                            for (long h = random.Next(Lowest, Lowest + Heights), to = h + 4; h < to; h++)
                                if (rows.FindById(h) is { Active: true } stale)
                                {
                                    (stale.Active, stale.LastModifiedHeight) = (false, 65);
                                    rows.Update(stale);
                                }
                            break;
                        case 4: rows.Upsert(Enumerable.Range(0, 5).Select(_ => Some_()).GroupBy(r => r.Height).Select(g => g.First()).ToList()); break;
                        case 5:
                            var absent = Enumerable.Range(Lowest, Heights).Select(h => (long)h).Where(h => rows.FindById(h) == null).Take(4).Select(h => Header(h, random.Next(10, 60))).ToList();
                            if (absent.Count > 0) rows.InsertBulk(absent);
                            break;
                        default: rows.Upsert(Some_()); break;
                    }
                }

                AssertAsTheRows(db, random); // nothing attested
                for (var round = 0; round < 80; round++)
                {
                    for (var n = random.Next(1, 5); n > 0; n--) Write();
                    found += AssertAsTheRows(db, random);
                    if (round % 8 == 3)
                    {
                        var asks = Enumerable.Range(0, 10).Select(_ => Some(random)).ToList();
                        var before = asks.Select(a => a.ByRows(db)).ToList();
                        Assert.True(db.BeginTrans());
                        for (var n = 0; n < 4; n++) Write();
                        AssertAsTheRows(db, random);
                        // Another thread sees none of it yet, before and after this one has asked.
                        Assert.Equal(before, Task.Run(() => asks.Select(a => a.Kept(db)).ToList()).GetAwaiter().GetResult());
                        AssertAsTheRows(db, random);
                        if (random.Next(2) == 0) { Assert.True(db.Rollback()); keptBack++; Assert.Equal(before, asks.Select(a => a.Kept(db))); }
                        else Assert.True(db.Commit());
                        AssertAsTheRows(db, random);
                    }
                    if (round == 30)
                    {
                        BtcAttestStore.WipeAll(db);
                        Assert.Equal(long.MaxValue, AttestedHeaderTimes.FirstSince(0, db));
                        Assert.Equal(150, AttestedHeaderTimes.FirstTimedFrom(0, 150, 0, db));
                    }
                    if (round % 25 != 20) continue;
                    db.Dispose();
                    db = Open("headers.db");
                    AssertAsTheRows(db, random);
                }
            }
            finally { db.Dispose(); }
            Assert.True(found > 150 && keptBack > 0, $"{found} headers found, {keptBack} transactions taken back");
        }

        /// <summary>More headers written than are told apart: all are read again, and the ones after them alone.</summary>
        [Fact]
        public void AfterMoreWritesThanAreToldApart_TheAnswersAreTheRows()
        {
            var db = BtcAttestStore.Db;
            var random = new Random(3);
            Rows(db).Insert(Header(99, 20));
            Assert.Equal(99, AttestedHeaderTimes.FirstSince(20, db));
            Rows(db).InsertBulk(Enumerable.Range(Lowest, StoreRoom.CollectionRevision.MostWritten + 5).Select(h => Header(h, 30)));
            Assert.Equal(Lowest, AttestedHeaderTimes.FirstSince(21, db));
            AssertAsTheRows(db, random, 10);
            var one = Rows(db).FindById(150L);
            one.Active = false;
            Rows(db).Update(one);
            Assert.Equal(151, AttestedHeaderTimes.FirstTimedFrom(0, 400, 0, db));
            AssertAsTheRows(db, random, 10);
        }

        /// <summary>Threads that ask while headers are written get the answer before or after a write, and once it is done the one after it.</summary>
        [Fact]
        public async Task WhileHeadersAreWritten_AnAnswerIsNeverOlderThanTheLastWriteDone()
        {
            var db = BtcAttestStore.Db;
            Rows(db).InsertBulk(Enumerable.Range(0, 200).Select(h => Header(h, 1)));
            long done = 0;
            var stop = false;
            var asking = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            {
                var asked = 0;
                while (!Volatile.Read(ref stop))
                {
                    var least = Interlocked.Read(ref done);
                    var first = AttestedHeaderTimes.FirstTimedFrom(0, 200, 0, db); // one above the highest header no longer active
                    Assert.True(first >= least && first <= Interlocked.Read(ref done) + 1, $"answered {first} once {least} was written");
                    asked++;
                }
                return asked;
            })).ToList();
            for (var h = 0L; h < 150; h++)
            {
                if (h % 10 == 0) Assert.True(db.BeginTrans());
                var row = Rows(db).FindById(h);
                row.Active = false;
                Rows(db).Update(row);
                if (h % 10 == 0) Assert.True(db.Commit());
                Interlocked.Exchange(ref done, h + 1);
            }
            Volatile.Write(ref stop, true);
            Assert.All(await Task.WhenAll(asking), n => Assert.True(n > 0));
            Assert.Equal(150, AttestedHeaderTimes.FirstTimedFrom(0, 200, 0, db));
        }

        [Fact]
        public void AfterARestore_TheAnswersAreTheSnapshots()
        {
            var updating = Globals.TreisUpdating;
            try
            {
                Globals.TreisUpdating = false;
                using var writing = StateWriteContext.WritingAt(100);
                Rows(BtcAttestStore.Db).InsertBulk(Enumerable.Range(1, 20).Select(h => Header(h, 90)));
                StateSnapshotService.UpdateCycleAsync(100).GetAwaiter().GetResult();
                var slot = StateSnapshotService.GetSlots().First(s => s.Height == 100);
                Rows(BtcAttestStore.Db).UpdateMany("{ Active: false }", "_id > 10");
                Rows(BtcAttestStore.Db).Insert(Header(21, 95));
                Assert.Equal(21, AttestedHeaderTimes.FirstTimedFrom(0, 22, 0, null));
                Assert.Equal(21, AttestedHeaderTimes.FirstSince(91, null));

                BtcAttestStore.WipeAll();
                Assert.Equal(long.MaxValue, AttestedHeaderTimes.FirstSince(0, null));
                Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Assert.Equal(1, AttestedHeaderTimes.FirstTimedFrom(0, 21, 0, null));
                Assert.Equal(long.MaxValue, AttestedHeaderTimes.FirstSince(91, null));
                AssertAsTheRows(BtcAttestStore.Db, new Random(4));
            }
            finally { Globals.TreisUpdating = updating; }
        }

        /// <summary>However many headers there are, asking reads none of them, and after a block's headers only those.</summary>
        [Theory]
        [InlineData(200)]
        [InlineData(1_000)]
        public void HeadersAreReadOnce_AndAfterAWriteThoseWrittenAlone(int headers)
        {
            Rows(BtcAttestStore.Db).InsertBulk(Enumerable.Range(1, headers).Select(h => Header(h, 10 + h / 10)));
            var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            (long, long) Ask() => (AttestedHeaderTimes.FirstSince(12, null), AttestedHeaderTimes.FirstTimedFrom(0, headers + 1, 0, null));
            Assert.Equal((20L, 1L), Ask());
            Assert.Equal(headers, counts.Documents(BtcAttestStore.Headers));
            counts.Reset();
            for (var i = 0; i < 50; i++) Ask();
            Assert.Equal(0, counts.Queries(BtcAttestStore.Headers));

            using (StateWriteContext.WritingAt(500))
                for (var n = 1; n <= 3; n++)
                {
                    Assert.True(BtcHeader.TryParse(HexAt(Start), out var header));
                    BtcAttestStore.SaveHeader(headers + n, header!, 500);
                }
            counts.Reset();
            Ask();
            Assert.Equal(3, counts.Documents(BtcAttestStore.Headers));
            Ask();
            Assert.Equal(3, counts.Documents(BtcAttestStore.Headers));
        }

        /// <summary>A second table watched changes nothing in how the first one's writes are counted.</summary>
        [Fact]
        public void EachWatchedTable_CountsItsOwnWrites()
        {
            var keys = new StoreRoom.CollectionRevision("keys");
            var headers = new StoreRoom.CollectionRevision("headers", byId: true);
            using var db = new LiteDatabase(new StoreRoom(new LiteEngine(new EngineSettings { Filename = Path.Combine(_tempRoot, "watched.db") }), keys, headers));
            static BsonDocument Doc(int id) => new() { ["_id"] = id };
            (long, long) Versions() => (keys.Version, headers.Version);

            db.GetCollection("other").Insert(Doc(1));
            Assert.Equal((0L, 0L), Versions());
            db.GetCollection("keys").Insert(Doc(1));
            Assert.Equal((1L, 0L), Versions());
            db.GetCollection("headers").Insert(Doc(1));
            Assert.Equal((1L, 1L), Versions());

            Assert.True(db.BeginTrans());
            db.GetCollection("other").Insert(Doc(2));
            Assert.Equal((false, false), (keys.Pending, headers.Pending));
            db.GetCollection("keys").Upsert(Doc(2));
            Assert.Equal((true, false), (keys.Pending, headers.Pending));
            db.GetCollection("keys").Upsert(Doc(3));
            Assert.True(db.Commit());
            Assert.Equal((4L, 1L), Versions()); // each write, and the end
            Assert.Equal((false, false), (keys.Pending, headers.Pending));

            Assert.True(db.BeginTrans());
            db.GetCollection("headers").Upsert(Doc(2));
            Assert.Equal((false, true), (keys.Pending, headers.Pending));
            Assert.True(db.Rollback());
            Assert.Equal((4L, 3L), Versions());
            Assert.Equal((false, false), (keys.Pending, headers.Pending));

            // Which headers: by id where the write names them, any where it does not.
            Assert.Equal(new[] { 2 }, headers.Since(1).Ids!.Select(id => id.AsInt32));
            Assert.Empty(headers.Since(3).Ids!);
            Assert.Null(keys.Since(0).Ids);
            db.GetCollection("headers").DeleteMany("_id = 1");
            Assert.Null(headers.Since(3).Ids);
            Assert.Empty(headers.Since(4).Ids!);
            db.GetCollection("headers").Insert(new BsonDocument { ["Name"] = "without an id" });
            Assert.Null(headers.Since(4).Ids);
            db.RenameCollection("headers", "keys2");
            Assert.Equal((4L, 6L), Versions());
        }
    }
}
