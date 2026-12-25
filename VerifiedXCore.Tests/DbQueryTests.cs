using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// DbQuery's conditions are LiteDB.Query's with the value as a parameter: the same rows in the same order through the same
    /// index, and nothing kept by the database for each value looked up.
    /// </summary>
    public class DbQueryTests
    {
        private sealed class Row
        {
            public int Id { get; set; }
            public string? Name { get; set; }
            public long Sats { get; set; }
        }

        private const string Joined = "$.Name + '|' + $.Sats";

        [Fact]
        public void EveryCondition_ReadsTheRowsOfTheOneWithTheValueInItsText_ThroughTheSameIndex()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var rows = db.GetCollection<Row>("rows");
            var names = new[] { "a", "A", "a|b", "it's", "a\"b", "c\\d", "", "\u00e9", "@0", null };
            var rnd = new Random(5);
            rows.InsertBulk(Enumerable.Range(1, 400).Select(i => new Row { Id = i, Name = names[rnd.Next(names.Length)], Sats = rnd.Next(12) - 3 }));
            rows.EnsureIndex(x => x.Name);
            rows.EnsureIndex(x => x.Sats);
            rows.EnsureIndex("joined", Joined);

            var compared = 0;
            var read = new HashSet<string>();
            void Same(BsonExpression inText, BsonExpression asParameter)
            {
                List<int> Found(BsonExpression e) => rows.Find(e).ToList().Select(r => r.Id).ToList();
                Assert.Equal(Found(inText), Found(asParameter));
                Assert.Equal(rows.Query().Where(inText).OrderBy(x => x.Id).ToList().Select(r => r.Id), rows.Query().Where(asParameter).OrderBy(x => x.Id).ToList().Select(r => r.Id));
                Assert.Equal(rows.Count(inText), rows.Count(asParameter));
                string Read(BsonExpression e)
                {
                    var plan = rows.Query().Where(e).GetPlan()["index"];
                    return plan["name"].AsString + " " + plan["mode"].AsString.Split('(')[0];
                }
                if (read.Add(asParameter.Source)) Assert.Equal(Read(inText), Read(asParameter));          // once a condition: a plan asked for holds a read of the database
                compared++;
            }
            foreach (var name in names)
            {
                BsonValue value = name == null ? BsonValue.Null : new BsonValue(name);
                Same(Query.EQ("Name", value), DbQuery.EQ("Name", value));
                Same(Query.In("Name", value, "a", "no such name"), DbQuery.In("Name", new BsonValue[] { value, "a", "no such name" }));
                Same(Query.Between(Joined, name + "|", name + "|\uffff"), DbQuery.Between(Joined, name + "|", name + "|\uffff"));
                if (!string.IsNullOrEmpty(name)) Same(Query.StartsWith("Name", name), DbQuery.StartsWith("Name", name));
            }
            for (var sats = -5; sats < 12; sats++)
            {
                Same(Query.EQ("Sats", sats), DbQuery.EQ("Sats", sats));
                Same(Query.GT("Sats", sats), DbQuery.GT("Sats", sats));
                Same(Query.GTE("Sats", sats), DbQuery.GTE("Sats", sats));
                Same(Query.LT("Sats", sats), DbQuery.LT("Sats", sats));
                Same(Query.Between("Sats", sats, sats + 3), DbQuery.Between("Sats", sats, sats + 3));
            }
            Assert.Empty(rows.Find(DbQuery.In("Name", Array.Empty<BsonValue>())));
            foreach (var nothing in new[] { null, "", " " })                                              // not a look-up for every row
            {
                Assert.Throws<ArgumentNullException>(() => Query.StartsWith("Name", nothing));
                Assert.Throws<ArgumentNullException>(() => DbQuery.StartsWith("Name", nothing!));
            }
            Assert.Equal(3 * names.Length + (names.Length - 2) + 5 * 17, compared);
            Assert.Equal(9, read.Count);
        }

        /// <summary>What the database keeps of the conditions it has compiled (one entry a text, for as long as the process runs).</summary>
        internal static int Kept() => typeof(BsonExpression).GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Select(f => f.GetValue(null)).OfType<System.Collections.ICollection>().Sum(c => c.Count);

        /// <summary>
        /// Runs <paramref name="round"/> with a value of its own each time, a few times first so that every condition it uses
        /// has been seen, and checks that the rounds after those leave the database nothing to keep.
        /// </summary>
        internal static async Task KeepsNothing(int rounds, Func<int, Task> round)
        {
            for (var i = 0; i < 3; i++) await round(i);
            var before = Kept();
            for (var i = 3; i < rounds + 3; i++) await round(i);
            Assert.InRange(Kept() - before, 0, rounds / 2);                 // one text a round is at least one entry a round
        }

        internal static Task KeepsNothing(int rounds, Action<int> round) =>
            KeepsNothing(rounds, i => { round(i); return Task.CompletedTask; });

        /// <summary>
        /// The database's own ids and stamps are given as they were read, whatever their kind: the value written into the text
        /// and the value given as a parameter are the same one, down to every character a text can hold.
        /// </summary>
        [Fact]
        public void AValueOfAnyKind_IsTheOneTheTextHeld()
        {
            void SameValue(BsonValue value)
            {
                // Told apart to the character: a row that holds the value meets the condition only if that is what it looks for.
                var row = new BsonDocument { ["Name"] = value };
                foreach (var condition in new[] { Query.EQ("Name", value), DbQuery.EQ("Name", value) })
                    Assert.True(condition.Execute(row, Collation.Binary).Single().AsBoolean, condition.Source);
            }
            for (var from = 0; from <= char.MaxValue; from += 128)             // every character, among others and at the ends
                SameValue(new string(Enumerable.Range(from, 128).Select(c => (char)c).ToArray()));
            foreach (var value in new BsonValue[]
            {
                BsonValue.Null, true, false, 0, -1, int.MinValue, int.MaxValue, 0L, -1L, 5_000_000_000L, long.MinValue, long.MaxValue, 0.1M, decimal.MaxValue, -0.00000001M, 1.5d,
                Guid.NewGuid(), Guid.Empty, ObjectId.NewObjectId(), new byte[] { 0, 1, 255 }, new BsonArray { 1, "a", 2L },
            })
                SameValue(value);
        }

        /// <summary>A collection read a page at a time by its ids, as a snapshot copies one, gives every row once whatever the ids are.</summary>
        [Fact]
        public void PagesByTheLastIdRead_GiveEveryRowOnce()
        {
            using var db = new LiteDatabase(new MemoryStream());
            foreach (var (name, ids) in new (string, Func<int, BsonValue>)[]
                { ("guids", _ => Guid.NewGuid()), ("objects", _ => ObjectId.NewObjectId()), ("longs", i => (long)i * i - 7), ("ints", i => i), ("texts", i => $"id'{i}\"\\") })
            {
                var rows = db.GetCollection(name);
                rows.InsertBulk(Enumerable.Range(0, 95).Select(i => new BsonDocument { ["_id"] = ids(i) }));
                var read = new List<BsonValue>();
                for (BsonValue? after = null; read.Count <= 95;)
                {
                    var page = (after == null ? rows.Query() : rows.Query().Where(DbQuery.GT("_id", after))).OrderBy("_id").Limit(10).ToList();
                    if (page.Count == 0) break;
                    read.AddRange(page.Select(d => d["_id"]));
                    after = read[^1];
                }
                Assert.Equal(rows.FindAll().Select(d => d["_id"]).ToList(), read);
                Assert.Equal(95, rows.DeleteMany(DbQuery.In("_id", read)));
            }
        }

        [Fact]
        public void LookingUpManyValues_LeavesNothingBehindForEach()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var rows = db.GetCollection<Row>("rows");
            rows.EnsureIndex(x => x.Name);
            var tag = Guid.NewGuid().ToString("N");
            int Grown(Func<string, BsonExpression> condition)
            {
                rows.Find(condition(tag + "first")).ToList();
                var before = Kept();
                for (var i = 0; i < 2_000; i++) rows.Find(condition(tag + i)).ToList();
                return Kept() - before;
            }
            Assert.True(Grown(v => Query.EQ("Name", v)) >= 2_000, "what the database keeps was not found");
            Assert.InRange(Grown(v => DbQuery.EQ("Name", v)), 0, 200);                          // others' tests may add a few meanwhile
            Assert.InRange(Grown(v => DbQuery.In("Name", new BsonValue[] { v, v + "x" })), 0, 200);
            Assert.InRange(Grown(v => DbQuery.Between("Name", v, v + "x")), 0, 200);
            Assert.InRange(Grown(v => DbQuery.StartsWith("Name", v)), 0, 200);
        }
    }
}
