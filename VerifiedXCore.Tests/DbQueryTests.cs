using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
            Assert.Equal(3 * names.Length + 5 * 17, compared);
            Assert.Equal(8, read.Count);
        }

        /// <summary>What the database keeps of the conditions it has compiled (one entry a text, for as long as the process runs).</summary>
        private static int Kept() => typeof(BsonExpression).GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Select(f => f.GetValue(null)).OfType<System.Collections.ICollection>().Sum(c => c.Count);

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
        }
    }
}
