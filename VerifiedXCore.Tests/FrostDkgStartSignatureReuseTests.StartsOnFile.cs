using System;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The record of the starts a validator took and refused, as its database has it: how it is cleared, and what a restart makes of rows that a
    /// failed write left behind.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        /// <summary>The database's log, which every write goes to before it is done.</summary>
        private sealed class CountedLog : MemoryStream
        {
            public int Writes;
            public override void Write(byte[] buffer, int offset, int count) { Writes++; base.Write(buffer, offset, count); }
        }

        /// <summary>
        /// Many starts past their time go in one write, not in one for each: whoever found them held the record for that long, and every other start waited.
        /// The clean-up drops them too, so they are not left for the next start to find.
        /// </summary>
        [Theory]
        [InlineData("the clean-up")]
        [InlineData("the next start")]
        [InlineData("a restart")]
        [InlineData("the room of the refused ones is needed")]
        [InlineData("the room of all is needed")]
        public void StartsThatAreDropped_GoInOneWrite(string by)
        {
            const int many = 400;
            var (now, prior, priorSeen, priorRefused) = (TimeUtil.GetTime(), DbContext.DB_vBTC, FrostSessionStorage.MaxSeenDkgStarts, FrostSessionStorage.MaxDkgStartsAskedForFee);
            var log = new CountedLog();
            using var store = new LiteDatabase(new MemoryStream(), null, log);
            var longAgo = now - 2 * StartMaxAge - 60;
            try
            {
                DbContext.DB_vBTC = store;
                var at = by == "the room of all is needed" ? now : longAgo;
                for (var i = 0; i < many; i++)
                {
                    if (by == "the room of the refused ones is needed") FrostSessionStorage.NoteDkgStartAskedForFee($"refused-{i}", at, $"xLeader{i % 40}", "xCoordinator", 1M);
                    else Assert.True(FrostSessionStorage.NoteDkgStart($"taken-{i}", at, by == "the room of all is needed" ? "xLeader" : $"xLeader{i % 40}"));
                }
                Assert.Equal(many, UsedDkgStartStore.Load().Count);
                (FrostSessionStorage.MaxSeenDkgStarts, FrostSessionStorage.MaxDkgStartsAskedForFee) = by.StartsWith("the room of") ? (many, many) : (priorSeen, priorRefused);

                int Writes() { store.Checkpoint(); return log.Writes; }                       // once all are done: the database writes on a thread of its own
                var before = Writes();
                if (by == "the clean-up")
                {
                    FrostSessionStorage.CleanupOldSessions();                               // a withdrawal's signing start runs this one: it has no part in it
                    Assert.Equal(before, Writes());
                    FrostSessionStorage.DropKeyCeremonyStartsPastTheirTime(now);
                }
                else if (by == "a restart") Restart(0);
                else if (by == "the room of the refused ones is needed") FrostSessionStorage.NoteDkgStartAskedForFee("new", now, "xNew", "xCoordinator", 1M);
                else Assert.True(FrostSessionStorage.NoteDkgStart("new", now, "xNew"));

                var left = UsedDkgStartStore.Load();
                Assert.Equal(by == "the room of all is needed" ? many / 2 : 0, left.Count(s => s.SessionId != "new"));
                Assert.InRange(Writes() - before, 1, many / 4);
            }
            finally
            {
                (DbContext.DB_vBTC, FrostSessionStorage.MaxSeenDkgStarts, FrostSessionStorage.MaxDkgStartsAskedForFee) = (prior, priorSeen, priorRefused);
                FrostSessionStorage.ForgetDkgStarts();
            }
        }

        /// <summary>
        /// A change of a start's row failed, and it was written down anew: it has two rows. It is known up to the time of the later one after a restart, and
        /// the other row is gone.
        /// </summary>
        [Fact]
        public void OfTwoRowsForOneStart_TheLaterOneStands()
        {
            var now = TimeUtil.GetTime();
            var older = UsedDkgStartStore.Add(new UsedDkgStartStore.Start { SessionId = "twice", Leader = "xLeader", At = now - StartMaxAge, NamesTime = now - StartMaxAge });
            var later = UsedDkgStartStore.Add(new UsedDkgStartStore.Start { SessionId = "twice", Leader = "xLeader", At = now, NamesTime = now });
            Assert.True(older > 0 && later > older);
            Restart(0);
            Assert.Equal((later, now), (Assert.Single(UsedDkgStartStore.Load()).Id, UsedDkgStartStore.Load()[0].At));
            // Past the older one's time: refused still, here and after another restart.
            Assert.True(FrostSessionStorage.NoteDkgStart("another", now + StartMaxAge + 1, "xOther"));
            Assert.False(FrostSessionStorage.NoteDkgStart("twice", now + StartMaxAge + 1, "xLeader"));
            Restart((int)StartMaxAge + 1);
            Assert.True(FrostSessionStorage.DkgStartWasSeen("twice", "xLeader", now));
        }

        /// <summary>
        /// The key that says which entry a leader's forgotten starts have cannot be used. A new one takes its place in the database, not only in memory: what is
        /// forgotten from then on is refused after every restart. The times written down by the lost key are nobody's any more, and go.
        /// </summary>
        [Theory]
        [InlineData("a text")]
        [InlineData("nothing")]
        [InlineData("empty")]
        [InlineData("no row")]
        public void AKeyThatCannotBeUsed_IsMadeAnew_AndStays(string holds)
        {
            var (now, prior) = (TimeUtil.GetTime(), FrostSessionStorage.MaxSeenDkgStarts);
            var first = UsedDkgStartStore.ForgottenKey();
            Assert.Equal(first, UsedDkgStartStore.ForgottenKey());
            UsedDkgStartStore.SaveForgotten(5, now);
            var rows = DbContext.DB_vBTC.GetCollection(UsedDkgStartStore.ForgottenCollection);
            var row = rows.FindAll().Single(r => r["Key"].IsBinary);
            if (holds == "no row") Assert.True(rows.Delete(row["_id"]));
            else
            {
                row["Key"] = holds == "a text" ? "not a key" : holds == "empty" ? Array.Empty<byte>() : BsonValue.Null;
                Assert.True(rows.Update(row));
            }
            FrostSessionStorage.MaxSeenDkgStarts = 9;
            try
            {
                Restart(0);
                var known = UsedDkgStartStore.ForgottenKey();
                Assert.NotEqual(first, known);
                Assert.Empty(UsedDkgStartStore.LoadForgotten(0));
                for (var i = 0; i < 8; i++) Assert.True(FrostSessionStorage.NoteDkgStart($"often-{i}", now, "xOften", out _, now - 60 + i));
                for (var i = 0; i < 2; i++) Assert.True(FrostSessionStorage.NoteDkgStart($"other-{i}", now, $"xOther{i}", out _, now - 30));
                for (var again = 0; again < 3; again++)
                {
                    Assert.False(FrostSessionStorage.DkgStartWasSeen("often-3"));                                       // forgotten, and refused for its time
                    Assert.Equal(FrostSessionStorage.DkgStartsOfLeaderFullReason, FrostSessionStorage.DkgStartRecordRefusal("xOften", now, now - 57));
                    Assert.Equal(known, UsedDkgStartStore.ForgottenKey());
                    Restart(0);
                }
            }
            finally { FrostSessionStorage.MaxSeenDkgStarts = prior; }
        }
    }
}
