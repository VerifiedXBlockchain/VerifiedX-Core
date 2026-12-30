using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A producer goes over its whole pool before it cuts it to a block's size: which reserve transactions are a Recover(), and
    /// which names and shop URLs are asked for twice. It reads one field of each transaction's Data for that, once, and builds
    /// nothing of the rest, so transactions with much else in their Data do not take the time a block has.
    /// </summary>
    [Collection("DbContextSequential")]
    public class PoolSizingReadsTests : IDisposable
    {
        private const int Waiting = 40;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock;

        public PoolSizingReadsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"pool_sizing_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            _priorLastBlock = Globals.LastBlock;
            DbContext.Initialize();
            Globals.LastBlock = new Block { Height = 100, Hash = "tip" };
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>28,000 characters of a list, close to the most a transaction holds.</summary>
        private static string Padding(string entry) => "[" + string.Join(",", Enumerable.Repeat(entry, 28_000 / (entry.Length + 1))) + "]";

        private static Transaction Tx(int i, TransactionType type, string data) => new()
        {
            Id = new ObjectId(1, 1, (short)type, i + 1), Hash = $"{type}-{i}", FromAddress = $"xSender{i}", ToAddress = "base", Nonce = i, Timestamp = TimeUtil.GetTime() - 100 + i,
            TransactionType = type, TransactionRating = TransactionRating.A, Signature = "x", Data = data,
        };

        private static List<Transaction> Pool(TransactionType type, Func<int, string> data) => Enumerable.Range(0, Waiting).Select(i => Tx(i, type, data(i))).ToList();

        private static int _made;
        /// <summary>A field that makes a transaction's Data one that no test had before: what was read once is kept.</summary>
        private static string New() => $"\"Made\":{++_made}";

        [Theory]
        [InlineData(TransactionType.RESERVE, "\"Function\":\"Recover()\"", "0")]
        [InlineData(TransactionType.RESERVE, "\"Function\":\"Recover()\"", "{}")]
        [InlineData(TransactionType.RESERVE, "\"Function\":\"Other()\"", "{}")]
        [InlineData(TransactionType.ADNR, "\"Function\":\"AdnrCreate()\",\"Name\":\"name#\"", "{}")]
        [InlineData(TransactionType.DSTR, "\"Function\":\"DecShopCreate()\",\"DecShop\":{\"DecShopURL\":\"shop#\"}", "{}")]
        public void TheWholePoolIsSized_WithoutBuildingWhatItsTransactionsCarry(TransactionType type, string fields, string entry)
        {
            foreach (var paddedFirst in new[] { true, false })
            {
                string Data(int i) => paddedFirst ? $"{{{New()},\"X\":{Padding(entry)},{fields.Replace("#", $"{i}")}}}" : $"{{{New()},{fields.Replace("#", $"{i}")},\"X\":{Padding(entry)}}}";
                MempoolSizeUtility.SizeMempoolDown(TransactionData.EarliestRegistrationPerName(Pool(type, Data))); // what is made once in a process
                var pool = Pool(type, Data);

                var before = GC.GetAllocatedBytesForCurrentThread();
                var sized = MempoolSizeUtility.SizeMempoolDown(TransactionData.EarliestRegistrationPerName(pool));
                var each = (GC.GetAllocatedBytesForCurrentThread() - before) / Waiting;

                Assert.InRange(sized.Count, 30, Waiting); // as many as a block holds
                // Measuring a transaction's size writes it out, about 0.2 MB. One read of its Data as an object is 1.4 MB and more.
                Assert.True(each < 600_000, $"{each:N0} bytes for each transaction ({type}, padding {(paddedFirst ? "first" : "last")})");
            }
        }

        /// <summary>
        /// A proposal asks up to five times for a waiting transaction, and the next one reads the pool again: its Data is read the
        /// first time only.
        /// </summary>
        [Fact]
        public async Task EachWaitingTransaction_IsReadOnce_HoweverManyBlocksItWaits()
        {
            // Full of numbers, which take as long to read as to build.
            var pad = Padding("3e-324");
            var waiting = Pool(TransactionType.RESERVE, i => $"{{{New()},\"Function\":\"{(i % 2 == 0 ? "Recover()" : "Other()")}\",\"X\":{pad}}}")
                .Concat(Pool(TransactionType.ADNR, i => $"{{{New()},\"Function\":\"AdnrCreate()\",\"Name\":\"name{i}\",\"X\":{pad}}}"))
                .Concat(Pool(TransactionType.DSTR, i => $"{{{New()},\"Function\":\"DecShopCreate()\",\"DecShop\":{{\"DecShopURL\":\"shop{i}\"}},\"X\":{pad}}}")).ToList();
            // A withdrawal request of a sender with reserve transactions: which of a sender's go with the lane is asked too.
            waiting.Add(Tx(Waiting, TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, "{\"Function\":\"VBTCWithdrawalRequest()\"}"));
            waiting[^1].FromAddress = "xSender0";
            (long, long, long) Read() => (MempoolSizeUtility.ReserveCalls.ReadsForTests, TransactionData.ClaimedNames.ReadsForTests, TransactionData.ClaimedShops.ReadsForTests);
            var pool = TransactionData.GetPool();
            var prior = Globals.CoinsInValueOrderHeight;
            Globals.CoinsInValueOrderHeight = 0;
            try
            {
                var (calls, names, shops) = Read();
                for (var block = 0; block < 3; block++)
                {
                    pool.DeleteAll();
                    foreach (var tx in waiting) Assert.NotNull(pool.InsertSafe(tx)); // a proposal takes out what it finds invalid
                    await TransactionData.ProcessTxPool();
                    Assert.Equal((calls + Waiting, names + Waiting, shops + Waiting), Read());
                }
            }
            finally { Globals.CoinsInValueOrderHeight = prior; }
        }

        /// <summary>
        /// A transaction is read as it comes to wait, from a peer, from this node itself or from before a restart, so a producer
        /// whose turn comes with the pool full has none of them to read.
        /// </summary>
        [Theory]
        [InlineData("a peer")]
        [InlineData("this node")]
        [InlineData("before a restart")]
        public async Task WhatWaits_WasReadAsItCameIn_NotByTheProducer(string from)
        {
            var pool = TransactionData.GetPool();
            MempoolEvictionUtility.InvalidateAdmissionStats();
            long Read() => MempoolSizeUtility.ReserveCalls.ReadsForTests + TransactionData.ClaimedNames.ReadsForTests + TransactionData.ClaimedShops.ReadsForTests;
            var before = Read();
            foreach (var (type, fields) in new[] { (TransactionType.RESERVE, "\"Function\":\"Recover()\""), (TransactionType.ADNR, "\"Name\":\"new-name\""), (TransactionType.DSTR, "\"DecShop\":{\"DecShopURL\":\"new-shop\"}") })
            {
                var tx = Tx((int)type, type, $"{{{New()},{fields},\"X\":{Padding("3e-324")}}}");
                tx.Fee = 1M;
                if (from == "a peer") Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason), reason);
                else if (from == "this node") Assert.True(await TransactionData.AddToPool(tx));
                else Assert.NotNull(pool.InsertSafe(tx)); // a row this process finds in its pool
            }
            if (from == "before a restart") await StartupService.ClearStaleMempool();
            Assert.Equal(before + 3, Read());

            Assert.Equal(3, MempoolSizeUtility.SizeMempoolDown(TransactionData.EarliestRegistrationPerName(pool.FindAll().ToList())).Count);
            Assert.Equal(before + 3, Read());
        }

        /// <summary>
        /// A node that is out of memory at the moment a transaction comes to wait takes it all the same, and does not take that for
        /// what the transaction says: it is read again when a producer asks.
        /// </summary>
        [Fact]
        public void WhatCouldNotBeReadAsItCameIn_IsReadWhenAProducerAsks()
        {
            MempoolEvictionUtility.InvalidateAdmissionStats();
            var pool = TransactionData.GetPool();
            var recover = Tx(0, TransactionType.RESERVE, $"{{{New()},\"Function\":\"Recover()\"}}");
            var name = Tx(1, TransactionType.ADNR, $"{{{New()},\"Function\":\"AdnrCreate()\",\"Name\":\"new-name\"}}");
            foreach (var tx in new[] { recover, name })
            {
                tx.Fee = 1M;
                Assert.True(MempoolEvictionUtility.IsDeadlineBound(Tx(2, TransactionType.RESERVE, $"{{{New()},\"Function\":\"Recover()\"}}"))); // read when it can be
                // Read for the first time as it is put in the pool.
                ConsensusData.BeforeTextReadForTests = () => throw new OutOfMemoryException();
                try { MempoolEvictionUtility.NoteInserted(tx); }
                finally { ConsensusData.BeforeTextReadForTests = null; }
                pool.InsertSafe(tx);
            }

            var waiting = pool.FindAll().ToList();
            Assert.All(waiting, row => Assert.Null(CandidateFacts.Known(row)));
            Assert.Equal(recover.Hash, Assert.Single(waiting, MempoolSizeUtility.InPriorityLane).Hash);
            Assert.Equal("adnr|new-name", CandidateFacts.Of(waiting.Single(x => x.Hash == name.Hash)).NameClaim);
            Assert.Contains("Recover()", SameBlockDebitGuard.WaitingReserveCalls.Of(recover));
            Assert.Null(ConsensusData.TextOf("{\"Function\":", "Function")); // Data that does not read is no fault of this node's
        }

        /// <summary>
        /// A transaction with a deadline that finds the pool full has what waits with one looked for: each reserve transaction's
        /// Data is read for the first such transaction, not for each.
        /// </summary>
        [Fact]
        public void AFullPool_IsReadForItsDeadlinesOnce_WhateverComes()
        {
            var pool = TransactionData.GetPool();
            foreach (var tx in Pool(TransactionType.RESERVE, i => $"{{{New()},\"Function\":\"{(i % 2 == 0 ? "CallBack()" : "Other()")}\",\"X\":{Padding("3e-324")}}}"))
                pool.InsertSafe(tx);
            var ttl = MempoolEvictionUtility.AdmissionSizeCacheTtl;
            MempoolEvictionUtility.AdmissionSizeCacheTtl = TimeSpan.FromHours(1);
            MempoolEvictionUtility.InvalidateAdmissionStats();
            try
            {
                MempoolEvictionUtility.GetAdmissionStats();
                var large = Tx(900, TransactionType.TX, new string('d', 5_000_000));
                for (var i = 0; i <= Globals.MaxMempoolSizeBytes / 5_000_000; i++) MempoolEvictionUtility.NoteInserted(large); // counted as if they waited
                var before = MempoolSizeUtility.ReserveCalls.ReadsForTests;
                for (var i = 1; i <= 3; i++)
                {
                    var callBack = Tx(1_000 + i, TransactionType.RESERVE, $"{{{New()},\"Function\":\"CallBack()\",\"Hash\":\"{i:x64}\"}}");
                    callBack.Fee = 1M;
                    Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(callBack, pool, out var reason));
                    Assert.Contains("maximum size", reason);
                    Assert.Equal(before + Waiting + i, MempoolSizeUtility.ReserveCalls.ReadsForTests);
                }
            }
            finally
            {
                MempoolEvictionUtility.AdmissionSizeCacheTtl = ttl;
                MempoolEvictionUtility.InvalidateAdmissionStats();
            }
        }

        /// <summary>One name asked for twice goes to the one seen first, in any case and at any length; names that differ stay.</summary>
        [Theory]
        [InlineData(3)]
        [InlineData(256)]
        [InlineData(257)]
        [InlineData(20_000)]
        public void ANameAskedForTwice_GoesToTheFirst_AtAnyLength(int length)
        {
            foreach (var (type, before, after) in new[] { (TransactionType.ADNR, "\"Name\":\"", "\""), (TransactionType.DSTR, "\"DecShop\":{\"DecShopURL\":\"", "\"}") })
            {
                Transaction For(int i, string name) => Tx(i, type, $"{{{New()},{before}{name}{after}}}");
                var name = new string('a', length);
                var (first, again, other) = (For(1, name), For(2, name.ToUpperInvariant()), For(3, name[..^1] + "b"));
                Assert.Equal(new[] { other, first }, TransactionData.EarliestRegistrationPerName(new List<Transaction> { again, other, first }));
                Assert.InRange(TransactionData.ClaimOf(first).Length, 1, 300); // what is kept of it is short, whatever it claims
            }
        }

        [Theory]
        [InlineData("{\"Function\":\"Recover()\"}", true, true)]
        [InlineData("{\"X\":{\"Function\":\"Other()\"},\"Function\":\"\\u0052ecover()\"}", true, true)] // written another way, and after an object with that name in it
        [InlineData("{\"Function\":\"Other()\",\"Function\":\"Recover()\"}", true, true)] // the last counts, as its own rules read it
        [InlineData("{\"Function\":\"Recover()\",\"Function\":\"Other()\"}", false, false)]
        [InlineData("{\"Function\":\"CallBack()\",\"Hash\":\"ab\"}", false, true)]
        [InlineData("{\"X\":{\"Function\":\"Recover()\"}}", false, false)]
        [InlineData("{\"Function\":\"Recover()\"", false, false)] // does not read
        [InlineData("[{\"Function\":\"Recover()\"}]", false, false)]
        [InlineData("", false, false)]
        [InlineData(null, false, false)]
        public void ARecoverAndACallBack_AreToldAsTheirOwnRulesReadThem(string? data, bool recover, bool deadline)
        {
            var tx = Tx(0, TransactionType.RESERVE, data!);
            Assert.Equal(deadline, MempoolSizeUtility.InPriorityLane(tx));
            Assert.Equal(recover, SameBlockDebitGuard.IsReserveRecover(tx));
            Assert.Equal(deadline, MempoolEvictionUtility.IsDeadlineBound(tx));
            tx.TransactionType = TransactionType.TX; // no other transaction is a reserve's call, whatever it carries
            Assert.False(MempoolSizeUtility.InPriorityLane(tx) || MempoolEvictionUtility.IsDeadlineBound(tx));
        }

        /// <summary>The field reader gives what reading the whole object gives, on Data of every form, sound or broken.</summary>
        [Fact]
        public void OneField_ReadsAsInTheWholeObject()
        {
            static string? Whole(string data, string name, string? inner)
            {
                try { var o = ConsensusData.ParseObjectNoDates(data); return (string?)(inner == null ? o[name] : o[name]?[inner]); }
                catch (Exception) { return null; }
            }
            var random = new Random(1052);
            string One(params string[] from) => from[random.Next(from.Length)];
            string Value(int depth) => random.Next(depth > 3 ? 11 : 15) switch
            {
                0 => "1", 1 => "-2.50", 2 => "1e400", 3 => "null", 4 => "true", 5 => "\"\"", 6 => "\"2026-12-24T01:02:03Z\"", 7 => "\"\\u0041b\"", 8 => "'c'",
                9 => One("undefined", "NaN", "0x1F", "012", "/*c*/ 5", new string('9', 400)), 10 => "\"Recover()\"",
                11 => $"[{Value(depth + 1)},{Value(depth + 1)}]", 12 => $"new {One("Date", "Date", "")}({Value(depth + 1)})", _ => Object(depth + 1),
            };
            string Object(int depth)
            {
                var text = new StringBuilder("{");
                for (var i = random.Next(4); i >= 0; i--)
                    text.Append(One("\"a\"", "\"b\"", "\"\\u0061\"", "a", "\"A\"", "/*c*/\"a\"")).Append(':').Append(Value(depth)).Append(i > 0 || random.Next(12) == 0 ? "," : "");
                return text.Append('}').ToString();
            }
            var (read, compared) = (0, 0);
            for (var i = 0; i < 10_000; i++)
            {
                var data = One("", "", "", " ", "/*c*/") + Object(0) + One("", "", "", "", " ", "/*c*/", "{}", "x");
                if (random.Next(4) == 0) data = data.Remove(random.Next(data.Length), 1); // broken anywhere
                foreach (var inner in new[] { null, "b", "a" })
                {
                    var whole = Whole(data, "a", inner);
                    Assert.True(whole == ConsensusData.TextOf(data, "a", inner), $"{inner}: {data}");
                    compared++;
                    if (whole != null) read++;
                }
            }
            Assert.InRange(read, compared / 20, compared); // enough of them hold the field
        }
    }
}
